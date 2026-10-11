using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimBridgeServer;

internal sealed class MapClickDispatchResult
{
    public bool Success { get; set; }

    public string Message { get; set; } = string.Empty;

    public ContextMenuSnapshot Snapshot { get; set; }

    public string GestureKind { get; set; } = "click";

    // Screen-space gestures: windows the injected events were handed to, and windows under the
    // point that never received one (an empty list is the expected case).
    public List<string> DeliveredWindowTypes { get; set; } = [];

    public List<string> UndeliveredWindowTypes { get; set; } = [];

    // One entry per event handed to a window: what the window code did with it.
    public List<object> WindowDeliveries { get; set; } = [];

    // One entry per phase injected as the frame's own input event (see BeginGuiMasterEventInjection).
    public List<object> MasterEvents { get; set; } = [];
}

internal sealed class MapClickDispatchOptions
{
    public int Button { get; set; } = 1;

    public string ButtonName { get; set; } = "right";

    public EventModifiers Modifiers { get; set; } = EventModifiers.None;

    public string ModifiersText { get; set; } = "none";

    public int HoldDurationMs { get; set; }

    // Frames left uninjected after each phase, with the virtual pointer and button state held.
    // Map gestures replace every UI pass until they finish (0); UI gestures need real Layout and
    // Repaint passes in between, because widgets such as ReorderableWidget only notice a drag
    // start or a release on Repaint.
    public int SettleFrames { get; set; }

    public static MapClickDispatchOptions DefaultRightClick { get; } = new();
}

internal static class RimBridgeMapClickInjector
{
    private enum MapClickPhase
    {
        MouseDown = 0,
        Hold = 1,
        MouseDrag = 2,
        MouseUp = 3,
        Settling = 4
    }

    private enum KeyPressPhase
    {
        KeyDown = 0,
        KeyUp = 1
    }

    private sealed class MapClickRequest
    {
        public IntVec3 ClickCell { get; set; } = IntVec3.Invalid;

        public IntVec3 EndCell { get; set; } = IntVec3.Invalid;

        public string TargetLabel { get; set; } = string.Empty;

        public Vector2 ScreenPositionInverted { get; set; }

        public Vector2 EndScreenPositionInverted { get; set; }

        public bool IsDrag { get; set; }

        public MapClickDispatchOptions Options { get; set; } = MapClickDispatchOptions.DefaultRightClick;

        public MapClickPhase Phase { get; set; } = MapClickPhase.MouseDown;

        public int PhaseInjectedFrame { get; set; } = -1;

        public int HoldUntilTicks { get; set; } = -1;

        public int PointerToken { get; set; }

        public bool ScreenSpace { get; set; }

        public FloatMenu MenuBefore { get; set; }

        public int PassThroughUntilFrame { get; set; } = -1;

        public int DownInjectedFrame { get; set; } = -1;

        public int DragInjectedFrame { get; set; } = -1;

        public int UpInjectedFrame { get; set; } = -1;

        public bool Settled => Options.SettleFrames > 0;

        // Set by the Root.OnGUI prefix for the pass it injects into, so the UIRoot prefix of the
        // same pass injects too, whatever event Root already replaced.
        public bool InjectingThisPass { get; set; }

        // Window under the point for the pass being injected. When set, only that window's
        // callback gets the event; the UIRoot body keeps its real Layout pass so the window
        // stack registers and lays out its windows as usual.
        public Window WindowTargetThisPass { get; set; }

        public HashSet<string> DeliveredWindowTypes { get; } = [];

        public HashSet<string> UndeliveredWindowTypes { get; } = [];

        public List<object> WindowDeliveries { get; } = [];

        public List<object> MasterEvents { get; } = [];

        // Set when this pass's input event itself carries the gesture (Unity's master event was
        // rewritten before the pass began), so every window sees it the way it sees a real click.
        public bool MasterEventThisPass { get; set; }

        public TaskCompletionSource<MapClickDispatchResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class KeyPressRequest
    {
        public KeyCode KeyCode { get; set; } = KeyCode.None;

        public char Character { get; set; }

        public EventModifiers Modifiers { get; set; } = EventModifiers.None;

        public KeyPressPhase Phase { get; set; } = KeyPressPhase.KeyDown;

        public int PhaseInjectedFrame { get; set; } = -1;

        public TaskCompletionSource<MapClickDispatchResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class InjectionState
    {
        public bool Active { get; set; }

        public bool PassThrough { get; set; }

        public Event PreviousEvent { get; set; }

        public Event InjectedEvent { get; set; }

        public EventType ObservedRawType { get; set; }
    }

    internal sealed class WindowInjectionState
    {
        public bool Active { get; set; }

        public Event PreviousEvent { get; set; }

        public Event Injected { get; set; }

        public EventType IntendedType { get; set; }

        public Vector2 ScreenPositionInverted { get; set; }

        public int Reasserts { get; set; }

        public int ReassertsOutsideClip { get; set; }

        public int TypeNotRestored { get; set; }

        public List<object> Deliveries { get; set; }

        public string WindowType { get; set; } = string.Empty;

        public Vector2 LocalMousePosition { get; set; }

        public int MouseIsOverCalls { get; set; }

        public int MouseIsOverMatches { get; set; }

        public string UsedBy { get; set; }

        public bool? ClipEnabledAtHandoff { get; set; }

        public Vector2? AbsoluteMouseAtHandoff { get; set; }
    }

    private static WindowInjectionState _activeWindowDelivery;

    // Unity runs GUI.Window callbacks outside the MonoBehaviour OnGUI body - for a Layout pass
    // after it returns - so they never see an event swapped in and restored around
    // UIRoot.UIRootOnGUI. A screen gesture's event is kept here for the window under the point
    // and handed to that window's InnerWindowOnGUI in the same pass (see the Window patch below).
    private sealed class WindowPassEvent
    {
        public MapClickRequest Request { get; set; }

        public Event Event { get; set; }

        public int Frame { get; set; }

        public Window Target { get; set; }

        public Vector2 ScreenPositionInverted { get; set; }

        public bool Consumed { get; set; }
    }

    private static WindowPassEvent _windowPassEvent;

    // A screen gesture written into Unity's master event before an OnGUI pass begins. Fields
    // saved so the event can be put back when the rewrite came too late for GUIClip.
    private sealed class MasterPassEvent
    {
        public MapClickRequest Request { get; set; }

        public Event Master { get; set; }

        public int Frame { get; set; }

        public Vector2 Physical { get; set; }

        public EventType SavedType { get; set; }

        public int SavedButton { get; set; }

        public Vector2 SavedPosition { get; set; }

        public Vector2 SavedDelta { get; set; }

        public EventModifiers SavedModifiers { get; set; }

        public int SavedClickCount { get; set; }
    }

    private static MasterPassEvent _masterPass;

    private static readonly Type GuiClipType = AccessTools.TypeByName("UnityEngine.GUIClip");

    private static readonly System.Reflection.MethodInfo GuiClipAbsoluteMouseMethod =
        AccessTools.Method(GuiClipType, "GetAbsoluteMousePosition");

    private static readonly System.Reflection.MethodInfo GuiClipEnabledGetter =
        AccessTools.PropertyGetter(GuiClipType, "enabled");

    private static Vector2? GuiClipAbsoluteMouse()
    {
        try
        {
            return GuiClipAbsoluteMouseMethod == null ? null : (Vector2)GuiClipAbsoluteMouseMethod.Invoke(null, null);
        }
        catch
        {
            return null;
        }
    }

    private static bool? GuiClipEnabled()
    {
        try
        {
            return GuiClipEnabledGetter == null ? null : (bool)GuiClipEnabledGetter.Invoke(null, null);
        }
        catch
        {
            return null;
        }
    }

    internal sealed class RootInjectionState
    {
        public bool Active { get; set; }

        public Event PreviousEvent { get; set; }
    }

    private static readonly object Sync = new();
    private static readonly System.Reflection.FieldInfo FloatMenuOptionsField = AccessTools.Field(typeof(FloatMenu), "options");

    private static MapClickRequest _pendingRequest;
    private static KeyPressRequest _pendingKeyRequest;

    public static MapClickDispatchResult DispatchClick(IntVec3 clickCell, string targetLabel, MapClickDispatchOptions options = null, int timeoutMs = 2000)
    {
        return DispatchGesture(clickCell, IntVec3.Invalid, targetLabel, options, timeoutMs);
    }

    public static MapClickDispatchResult DispatchDrag(IntVec3 startCell, IntVec3 endCell, string targetLabel, MapClickDispatchOptions options = null, int timeoutMs = 2000)
    {
        return DispatchGesture(startCell, endCell, targetLabel, options, timeoutMs);
    }

    public static MapClickDispatchResult DispatchKeyPress(KeyCode keyCode, char character, EventModifiers modifiers, int timeoutMs = 2000)
    {
        var effectiveTimeoutMs = timeoutMs <= 0 ? 2000 : timeoutMs;

        KeyPressRequest request;
        try
        {
            request = RimBridgeMainThread.Invoke(() => QueueKeyRequest(keyCode, character, modifiers), timeoutMs: 5000);
        }
        catch (Exception ex)
        {
            return new MapClickDispatchResult
            {
                Success = false,
                Message = ex.Message
            };
        }

        if (!request.Completion.Task.Wait(effectiveTimeoutMs))
        {
            RimBridgeMainThread.Invoke(CancelPendingKeyRequest, timeoutMs: 5000);
            return new MapClickDispatchResult
            {
                Success = false,
                Message = $"Timed out waiting {effectiveTimeoutMs}ms for RimWorld to process the synthetic {keyCode} key press."
            };
        }

        return request.Completion.Task.GetAwaiter().GetResult();
    }

    // Screen-space gestures: positions are RimWorld UI logical pixels from the top-left corner,
    // the space get_ui_layout reports screenRect in. The event replaces a whole UIRoot pass, so
    // the window stack routes it like a real mouse event - whichever control is hit first wins.
    public static MapClickDispatchResult DispatchScreenClick(Vector2 screenPositionInverted, string targetLabel, MapClickDispatchOptions options, int timeoutMs = 2000)
    {
        return DispatchGestureCore(() => QueueScreenRequest(screenPositionInverted, null, targetLabel, options), options, isDrag: false, timeoutMs);
    }

    public static MapClickDispatchResult DispatchScreenDrag(Vector2 startScreenPositionInverted, Vector2 endScreenPositionInverted, string targetLabel, MapClickDispatchOptions options, int timeoutMs = 2000)
    {
        return DispatchGestureCore(() => QueueScreenRequest(startScreenPositionInverted, endScreenPositionInverted, targetLabel, options), options, isDrag: true, timeoutMs);
    }

    private static MapClickDispatchResult DispatchGesture(IntVec3 clickCell, IntVec3 endCell, string targetLabel, MapClickDispatchOptions options = null, int timeoutMs = 2000)
    {
        options ??= MapClickDispatchOptions.DefaultRightClick;
        return DispatchGestureCore(() => QueueRequest(clickCell, endCell, targetLabel, options), options, endCell.IsValid, timeoutMs);
    }

    private static MapClickDispatchResult DispatchGestureCore(Func<MapClickRequest> queue, MapClickDispatchOptions options, bool isDrag, int timeoutMs)
    {
        options ??= MapClickDispatchOptions.DefaultRightClick;
        timeoutMs = NormalizeTimeout(timeoutMs, options.HoldDurationMs);

        MapClickRequest request;
        try
        {
            request = RimBridgeMainThread.Invoke(queue, timeoutMs: 5000);
        }
        catch (Exception ex)
        {
            return new MapClickDispatchResult
            {
                Success = false,
                Message = ex.Message
            };
        }

        if (!request.Completion.Task.Wait(timeoutMs))
        {
            RimBridgeMainThread.Invoke(CancelPendingRequest, timeoutMs: 5000);
            return new MapClickDispatchResult
            {
                Success = false,
                Message = $"Timed out waiting {timeoutMs}ms for RimWorld to process the synthetic {options.ButtonName}-{(isDrag ? "drag" : "click")}."
            };
        }

        return request.Completion.Task.GetAwaiter().GetResult();
    }

    // Live 2026-10-11: an event handed to a window read EventType.Ignore before any window code
    // ran. Unity filters the type of a mouse event while GUIClip.enabled is false, and that flag
    // comes from GUIClip's absolute mouse position - taken from the frame's real input event when
    // the OnGUI pass begins, so with the real cursor outside the window every substituted mouse
    // event reads Ignore inside it, whatever its own type and position. No API sets that
    // position. So the gesture is written into Unity's master event itself, before the pass
    // begins (GUIUtility.BeginGUI, called natively for each OnGUI behaviour), for the Root
    // behaviour only. Root.OnGUI then checks that GUIClip took the position; if it did, the
    // whole pass - body and window callbacks - runs on what is to Unity a real click. If not,
    // the event is put back and the window hand-off below is used, reported in masterEvents.
    public static void BeginGuiMasterEventInjection(int instanceID)
    {
        lock (Sync)
        {
            _masterPass = null;

            var request = _pendingRequest;
            if (request == null || !request.Settled || !request.ScreenSpace)
                return;

            var root = Current.Root;
            if (root == null || root.GetInstanceID() != instanceID)
                return;

            var master = Event.current;
            if (master == null || master.rawType != EventType.Repaint || IsPassingThroughLocked(request))
                return;

            var logical = request.IsDrag && (request.Phase == MapClickPhase.MouseDrag || request.Phase == MapClickPhase.MouseUp || request.DragInjectedFrame >= 0)
                ? request.EndScreenPositionInverted
                : request.ScreenPositionInverted;
            var physical = logical * Prefs.UIScale;

            _masterPass = new MasterPassEvent
            {
                Request = request,
                Master = master,
                Frame = Time.frameCount,
                Physical = physical,
                SavedType = master.type,
                SavedButton = master.button,
                SavedPosition = master.mousePosition,
                SavedDelta = master.delta,
                SavedModifiers = master.modifiers,
                SavedClickCount = master.clickCount
            };

            master.type = PhaseEventType(request.Phase);
            master.button = request.Options.Button;
            master.clickCount = 1;
            master.modifiers = request.Options.Modifiers;
            master.mousePosition = physical;
            master.delta = request.Phase == MapClickPhase.MouseDrag
                ? (request.EndScreenPositionInverted - request.ScreenPositionInverted) * Prefs.UIScale
                : Vector2.zero;
        }
    }

    // Returns true when this pass runs on the rewritten master event.
    private static bool TryUseMasterPassLocked(MapClickRequest request)
    {
        var pass = _masterPass;
        _masterPass = null;
        if (pass == null || pass.Frame != Time.frameCount || !ReferenceEquals(pass.Request, request))
            return false;

        var absolute = GuiClipAbsoluteMouse();
        var took = ReferenceEquals(Event.current, pass.Master)
            && absolute.HasValue
            && (absolute.Value - pass.Physical).sqrMagnitude <= 2.25f;
        request.MasterEvents.Add(new
        {
            phase = request.Phase.ToString(),
            intendedAbsolute = new { x = pass.Physical.x, y = pass.Physical.y },
            guiClipAbsoluteMouse = absolute.HasValue ? new { x = absolute.Value.x, y = absolute.Value.y } : null,
            took,
            windowUnderPoint = Find.WindowStack?.GetWindowAt(pass.Physical / Prefs.UIScale)?.GetType().Name
        });

        if (took)
            return true;

        var master = pass.Master;
        master.type = pass.SavedType;
        master.button = pass.SavedButton;
        master.mousePosition = pass.SavedPosition;
        master.delta = pass.SavedDelta;
        master.modifiers = pass.SavedModifiers;
        master.clickCount = pass.SavedClickCount;
        return false;
    }

    private static EventType PhaseEventType(MapClickPhase phase)
    {
        return phase switch
        {
            MapClickPhase.MouseDown => EventType.MouseDown,
            MapClickPhase.MouseDrag => EventType.MouseDrag,
            MapClickPhase.MouseUp => EventType.MouseUp,
            _ => EventType.Layout
        };
    }

    public static void BeginRootOnGuiInjection(ref RootInjectionState state)
    {
        state = null;

        lock (Sync)
        {
            if (_pendingKeyRequest != null)
            {
                var keyRequest = _pendingKeyRequest;
                var previousEvent = Event.current;
                if (previousEvent?.type == EventType.Layout)
                    return;

                Event.current = CreateInjectedKeyEvent(keyRequest, previousEvent);
                if (Current.ProgramState != ProgramState.Playing)
                    keyRequest.PhaseInjectedFrame = Time.frameCount;
                state = new RootInjectionState
                {
                    Active = true,
                    PreviousEvent = previousEvent
                };
                return;
            }

            if (_pendingRequest == null)
            {
                _masterPass = null;
                return;
            }

            var request = _pendingRequest;
            if (request.Settled)
            {
                FlushUndeliveredWindowEventLocked();

                if (request.ScreenSpace && TryUseMasterPassLocked(request))
                {
                    MarkSettledInjection(request);
                    request.InjectingThisPass = true;
                    request.MasterEventThisPass = true;
                    request.WindowTargetThisPass = null;
                    EnsurePointerState(request);
                    state = new RootInjectionState
                    {
                        Active = true,
                        PreviousEvent = Event.current
                    };
                    return;
                }

                // Only the frame's Repaint pass is injected into: window callbacks of that pass run
                // after the OnGUI body, where the kept event can still reach them, and - unlike in
                // Layout, where Unity does not set up window and group clips - a window's GUI
                // clips are real, so local mouse positions and rects line up. A kept event no
                // window took is logged and reported as undeliveredWindowTypes.
                if (IsPassingThroughLocked(request) || Event.current?.rawType != EventType.Repaint)
                {
                    EnsurePointerState(request);
                    return;
                }

                MarkSettledInjection(request);
                request.InjectingThisPass = true;
                request.WindowTargetThisPass = Find.WindowStack?.GetWindowAt(GetCurrentMousePosition(request));
                if (request.WindowTargetThisPass != null)
                {
                    EnsurePointerState(request);
                    state = new RootInjectionState
                    {
                        Active = true,
                        PreviousEvent = Event.current
                    };
                    return;
                }
            }

            EnsurePointerState(request);
            var currentEvent = Event.current;
            Event.current = CreateInjectedEvent(request, currentEvent);
            state = new RootInjectionState
            {
                Active = true,
                PreviousEvent = currentEvent
            };
        }
    }

    public static void EndRootOnGuiInjection(RootInjectionState state)
    {
        if (state == null || !state.Active)
            return;

        Event.current = state.PreviousEvent;
        RimBridgeVirtualPointer.ScheduleSyntheticMouseStateClear();

        if (Current.ProgramState != ProgramState.Playing)
            AdvanceKeyPhaseAfterInjection();

        lock (Sync)
        {
            if (_pendingRequest != null)
            {
                _pendingRequest.InjectingThisPass = false;
                _pendingRequest.MasterEventThisPass = false;
                _pendingRequest.WindowTargetThisPass = null;
            }
        }
    }

    public static void BeginUiRootInjection(ref InjectionState state)
    {
        state = null;
        RimWorldHover.ClearHoverTargetForRealInput(Event.current);

        lock (Sync)
        {
            if (_pendingKeyRequest != null)
            {
                var keyRequest = _pendingKeyRequest;
                var previousEvent = Event.current;
                if (previousEvent?.type == EventType.Layout)
                    return;

                var injectedKeyEvent = CreateInjectedKeyEvent(keyRequest, previousEvent);
                keyRequest.PhaseInjectedFrame = Time.frameCount;

                state = new InjectionState
                {
                    Active = true,
                    PreviousEvent = previousEvent,
                    ObservedRawType = injectedKeyEvent.rawType
                };

                Event.current = injectedKeyEvent;
                return;
            }

            if (_pendingRequest == null)
                return;

            var request = _pendingRequest;
            if (request.Settled)
            {
                if (!request.InjectingThisPass)
                {
                    EnsurePointerState(request);
                    state = new InjectionState
                    {
                        Active = true,
                        PassThrough = true,
                        PreviousEvent = Event.current
                    };
                    return;
                }

                MarkSettledInjection(request);

                if (request.MasterEventThisPass)
                {
                    // Event.current already is the gesture; nothing to substitute or keep.
                    EnsurePointerState(request);
                    state = new InjectionState
                    {
                        Active = true,
                        PreviousEvent = Event.current,
                        ObservedRawType = Event.current?.rawType ?? EventType.Ignore
                    };
                    return;
                }
            }

            EnsurePointerState(request);

            var currentEvent = Event.current;
            var injectedEvent = CreateInjectedEvent(request, currentEvent);

            if (request.Phase == MapClickPhase.MouseDown)
            {
                request.PhaseInjectedFrame = Time.frameCount;
            }
            else if (request.Phase == MapClickPhase.MouseDrag)
            {
                request.PhaseInjectedFrame = Time.frameCount;
            }
            else if (request.Phase == MapClickPhase.MouseUp)
            {
                request.PhaseInjectedFrame = Time.frameCount;
            }

            state = new InjectionState
            {
                Active = true,
                PreviousEvent = currentEvent,
                InjectedEvent = injectedEvent,
                ObservedRawType = injectedEvent.rawType
            };

            if (!request.Settled || request.WindowTargetThisPass == null)
                Event.current = injectedEvent;
        }
    }

    public static void EndUiRootInjection(InjectionState state)
    {
        if (state == null || !state.Active)
            return;

        MapClickDispatchResult completedResult = null;
        MapClickRequest pendingRequest;

        lock (Sync)
        {
            pendingRequest = _pendingRequest;
        }

        Event.current = state.PreviousEvent;

        if (pendingRequest == null)
        {
            AdvanceKeyPhaseAfterInjection();
            return;
        }

        lock (Sync)
        {
            if (!ReferenceEquals(_pendingRequest, pendingRequest) || pendingRequest == null)
                return;

            if (pendingRequest.Settled)
            {
                if (!state.PassThrough && state.InjectedEvent != null)
                    KeepEventForWindowLocked(pendingRequest, state.InjectedEvent);

                if (!AdvanceSettledPhase(pendingRequest, state.PassThrough))
                    return;

                FlushUndeliveredWindowEventLocked();

                completedResult = TryBuildCompletionResultFromOpenMenu(pendingRequest, out var menuResult)
                    ? menuResult
                    : new MapClickDispatchResult
                    {
                        Success = true,
                        GestureKind = pendingRequest.IsDrag ? "drag" : "click",
                        Message = BuildCompletionMessage(pendingRequest.Options, pendingRequest.IsDrag, menuRemainedOpen: false)
                    };
                if (completedResult.Snapshot == null)
                    RimBridgeContextMenus.Clear();

                completedResult.DeliveredWindowTypes = pendingRequest.DeliveredWindowTypes.OrderBy(type => type).ToList();
                completedResult.UndeliveredWindowTypes = pendingRequest.UndeliveredWindowTypes.OrderBy(type => type).ToList();
                completedResult.WindowDeliveries = pendingRequest.WindowDeliveries.ToList();
                completedResult.MasterEvents = pendingRequest.MasterEvents.ToList();
                _windowPassEvent = null;
                ReleasePointerOverride(pendingRequest);
                _pendingRequest = null;
                pendingRequest.Completion.TrySetResult(completedResult);
                return;
            }

            if (pendingRequest.Phase == MapClickPhase.Hold && TryBuildCompletionResultFromOpenMenu(pendingRequest, out completedResult))
            {
                ReleasePointerOverride(pendingRequest);
                _pendingRequest = null;
                pendingRequest.Completion.TrySetResult(completedResult);
                return;
            }

            if (AdvancePhase(pendingRequest, state.ObservedRawType))
                return;

            if (TryBuildCompletionResultFromOpenMenu(pendingRequest, out completedResult))
            {
                ReleasePointerOverride(pendingRequest);
                _pendingRequest = null;
                pendingRequest.Completion.TrySetResult(completedResult);
                return;
            }

            RimBridgeContextMenus.Clear();
            completedResult = new MapClickDispatchResult
            {
                Success = true,
                GestureKind = pendingRequest.IsDrag ? "drag" : "click",
                Message = BuildCompletionMessage(pendingRequest.Options, pendingRequest.IsDrag, menuRemainedOpen: false)
            };

            ReleasePointerOverride(pendingRequest);
            _pendingRequest = null;
        }

        pendingRequest.Completion.TrySetResult(completedResult);
    }

    private static void AdvanceKeyPhaseAfterInjection()
    {
        KeyPressRequest completed = null;

        lock (Sync)
        {
            if (_pendingKeyRequest == null || _pendingKeyRequest.PhaseInjectedFrame != Time.frameCount)
                return;

            if (_pendingKeyRequest.Phase == KeyPressPhase.KeyDown)
            {
                _pendingKeyRequest.Phase = KeyPressPhase.KeyUp;
                _pendingKeyRequest.PhaseInjectedFrame = -1;
                return;
            }

            completed = _pendingKeyRequest;
            _pendingKeyRequest = null;
        }

        if (completed == null)
            return;

        var message = $"Dispatched a synthetic {completed.KeyCode} key press through RimWorld's live UI event path.";
        completed.Completion.TrySetResult(new MapClickDispatchResult
        {
            Success = true,
            GestureKind = "key",
            Message = message
        });
    }

    private static MapClickRequest QueueRequest(IntVec3 clickCell, IntVec3 endCell, string targetLabel, MapClickDispatchOptions options)
    {
        if (Current.ProgramState != ProgramState.Playing || Current.Game == null)
            throw new InvalidOperationException("RimWorld is not currently in a playable map state.");
        if (_pendingRequest != null)
            throw new InvalidOperationException("A synthetic map click is already pending.");
        if (_pendingKeyRequest != null)
            throw new InvalidOperationException("A synthetic key press is already pending.");

        if (Find.WindowStack?.FloatMenu != null)
            Find.WindowStack.TryRemove(Find.WindowStack.FloatMenu, doCloseSound: false);
        RimBridgeContextMenus.Clear();

        var request = new MapClickRequest
        {
            ClickCell = clickCell,
            EndCell = endCell,
            TargetLabel = targetLabel ?? string.Empty,
            ScreenPositionInverted = RimWorldState.CellCenter(clickCell).MapToUIPosition(),
            EndScreenPositionInverted = endCell.IsValid ? RimWorldState.CellCenter(endCell).MapToUIPosition() : RimWorldState.CellCenter(clickCell).MapToUIPosition(),
            IsDrag = endCell.IsValid,
            Options = options
        };
        _pendingRequest = request;
        return request;
    }

    private static KeyPressRequest QueueKeyRequest(KeyCode keyCode, char character, EventModifiers modifiers)
    {
        if (_pendingKeyRequest != null)
            throw new InvalidOperationException("A synthetic key press is already pending.");
        if (_pendingRequest != null)
            throw new InvalidOperationException("A synthetic click is already pending.");

        var request = new KeyPressRequest
        {
            KeyCode = keyCode,
            Character = character,
            Modifiers = modifiers
        };
        _pendingKeyRequest = request;
        return request;
    }

    private static MapClickRequest QueueScreenRequest(Vector2 startScreenPositionInverted, Vector2? endScreenPositionInverted, string targetLabel, MapClickDispatchOptions options)
    {
        if (Current.ProgramState != ProgramState.Playing || Current.Game == null)
            throw new InvalidOperationException("UI gestures are injected through the in-game UI root; RimWorld must be running a game.");
        if (_pendingRequest != null)
            throw new InvalidOperationException("A synthetic mouse gesture is already pending.");
        if (_pendingKeyRequest != null)
            throw new InvalidOperationException("A synthetic key press is already pending.");

        RimBridgeContextMenus.Clear();

        var request = new MapClickRequest
        {
            TargetLabel = targetLabel ?? string.Empty,
            ScreenPositionInverted = startScreenPositionInverted,
            EndScreenPositionInverted = endScreenPositionInverted ?? startScreenPositionInverted,
            IsDrag = endScreenPositionInverted.HasValue,
            Options = options ?? MapClickDispatchOptions.DefaultRightClick,
            ScreenSpace = true,
            MenuBefore = Find.WindowStack?.FloatMenu
        };
        _pendingRequest = request;
        return request;
    }

    private static void KeepEventForWindowLocked(MapClickRequest request, Event injectedEvent)
    {
        FlushUndeliveredWindowEventLocked();

        var position = GetCurrentMousePosition(request);
        var target = request.WindowTargetThisPass;
        if (target == null)
            return;

        _windowPassEvent = new WindowPassEvent
        {
            Request = request,
            Event = new Event(injectedEvent),
            Frame = Time.frameCount,
            Target = target,
            ScreenPositionInverted = position
        };
    }

    private static void FlushUndeliveredWindowEventLocked()
    {
        var kept = _windowPassEvent;
        if (kept == null || kept.Frame == Time.frameCount && !kept.Consumed)
            return;

        if (!kept.Consumed)
        {
            kept.Request.UndeliveredWindowTypes.Add(kept.Target.GetType().Name);
            Log.Warning($"[RimBridge] UI gesture: {kept.Event.type} kept for window {kept.Target.GetType().Name} was never handed to it.");
        }

        _windowPassEvent = null;
    }

    public static void BeginWindowInjection(Window window, ref WindowInjectionState state)
    {
        state = null;

        lock (Sync)
        {
            var kept = _windowPassEvent;
            if (kept == null
                || kept.Consumed
                || kept.Frame != Time.frameCount
                || !ReferenceEquals(kept.Target, window)
                || Event.current?.rawType != EventType.Repaint)
            {
                return;
            }

            // The window callback runs inside the window's GUI clip; native widgets read the
            // event's own mousePosition, so it has to be window-local here.
            var clipOrigin = UI.GUIToScreenPoint(Vector2.zero);
            var injected = new Event(kept.Event)
            {
                mousePosition = kept.ScreenPositionInverted - clipOrigin
            };
            var clipEnabled = GuiClipEnabled();
            var absoluteMouse = GuiClipAbsoluteMouse();

            kept.Consumed = true;
            kept.Request.DeliveredWindowTypes.Add(window.GetType().Name);
            state = new WindowInjectionState
            {
                Active = true,
                PreviousEvent = Event.current,
                Injected = injected,
                IntendedType = injected.type,
                ScreenPositionInverted = kept.ScreenPositionInverted,
                Deliveries = kept.Request.WindowDeliveries,
                WindowType = window.GetType().Name,
                LocalMousePosition = injected.mousePosition,
                ClipEnabledAtHandoff = clipEnabled,
                AbsoluteMouseAtHandoff = absoluteMouse
            };
            _activeWindowDelivery = state;
            Event.current = injected;
        }
    }

    public static void EndWindowInjection(WindowInjectionState state)
    {
        if (state == null || !state.Active)
            return;

        state.Active = false;
        var after = state.Injected;
        Event.current = state.PreviousEvent;

        lock (Sync)
        {
            if (ReferenceEquals(_activeWindowDelivery, state))
                _activeWindowDelivery = null;

            state.Deliveries.Add(new
            {
                window = state.WindowType,
                eventType = state.IntendedType.ToString(),
                typeAfterWindow = after.type.ToString(),
                rawTypeAfterWindow = after.rawType.ToString(),
                typeNotRestored = state.TypeNotRestored,
                button = after.button,
                localMousePosition = new { x = state.LocalMousePosition.x, y = state.LocalMousePosition.y },
                mouseIsOverCalls = state.MouseIsOverCalls,
                mouseIsOverMatches = state.MouseIsOverMatches,
                clipReasserts = state.Reasserts,
                clipReassertsOutsideVisibleRect = state.ReassertsOutsideClip,
                usedBy = state.UsedBy,
                guiClipEnabledAtHandoff = state.ClipEnabledAtHandoff,
                guiClipAbsoluteMouseAtHandoff = state.AbsoluteMouseAtHandoff.HasValue
                    ? new { x = state.AbsoluteMouseAtHandoff.Value.x, y = state.AbsoluteMouseAtHandoff.Value.y }
                    : null
            });
        }
    }

    private static readonly System.Reflection.MethodInfo GuiClipVisibleRectGetter =
        AccessTools.PropertyGetter(AccessTools.TypeByName("UnityEngine.GUIClip"), "visibleRect");

    // Unity's GUIClip keeps its own absolute mouse position, taken from the real input event when
    // the OnGUI pass starts. Every clip push/pop (BeginGroup, BeginScrollView, EndGroup, GUI.matrix)
    // recomputes the current event's mousePosition from it and turns a mouse event outside the
    // visible rect into EventType.Ignore - so a substituted event came out as Ignore at the real
    // cursor's position as soon as the window code opened a group. There is no API to set that
    // absolute position, so after each clip change the kept event's position is re-derived from
    // the gesture point and its type restored, with the same visible-rect rule Unity applies.
    public static void ReassertWindowEvent()
    {
        var delivery = _activeWindowDelivery;
        if (delivery == null)
            return;

        var current = Event.current;
        if (!ReferenceEquals(current, delivery.Injected) || current.type == EventType.Used)
            return;

        var local = delivery.ScreenPositionInverted - UI.GUIToScreenPoint(Vector2.zero);

        // The type is always restored. Applying Unity's own rule (Ignore outside
        // GUIClip.visibleRect) misfired live: 4 of 20 reasserts on the NBT row right-click fell
        // "outside" and left the event Ignore. Widgets' own hit tests use the position, so a
        // control outside the point still does not react; only clipped-away controls that sit
        // under the point could, which a real click would not reach.
        current.mousePosition = local;
        current.type = delivery.IntendedType;
        delivery.Reasserts++;
        if (GuiClipVisibleRectGetter != null && !((Rect)GuiClipVisibleRectGetter.Invoke(null, null)).Contains(local))
            delivery.ReassertsOutsideClip++;
        if (current.type != delivery.IntendedType)
            delivery.TypeNotRestored++;
    }

    // Diagnostics while a kept event is inside its window: how many Mouse.IsOver checks saw the
    // pointer, and which code consumed the event.
    public static void NoteMouseIsOver(bool matched)
    {
        var delivery = _activeWindowDelivery;
        if (delivery == null)
            return;

        delivery.MouseIsOverCalls++;
        if (matched)
            delivery.MouseIsOverMatches++;
    }

    public static void NoteEventUsed(Event usedEvent)
    {
        var delivery = _activeWindowDelivery;
        if (delivery == null || delivery.UsedBy != null || !ReferenceEquals(usedEvent, delivery.Injected))
            return;

        var frames = new System.Diagnostics.StackTrace(2, false).GetFrames() ?? [];
        delivery.UsedBy = string.Join(" <- ", frames
            .Take(5)
            .Select(frame => frame.GetMethod())
            .Where(method => method != null)
            .Select(method => (method.DeclaringType?.Name ?? "?") + "." + method.Name));
    }

    private static bool IsPassingThroughLocked(MapClickRequest request)
    {
        if (request.Phase == MapClickPhase.Settling)
            return true;

        if (request.Phase == MapClickPhase.Hold)
        {
            if (Time.frameCount <= request.PassThroughUntilFrame || unchecked(Environment.TickCount - request.HoldUntilTicks) < 0)
                return true;

            request.Phase = MapClickPhase.MouseUp;
            return false;
        }

        return Time.frameCount <= request.PassThroughUntilFrame;
    }

    private static void MarkSettledInjection(MapClickRequest request)
    {
        var frame = Time.frameCount;
        request.PhaseInjectedFrame = frame;
        switch (request.Phase)
        {
            case MapClickPhase.MouseDown:
                request.DownInjectedFrame = frame;
                break;
            case MapClickPhase.MouseDrag:
                request.DragInjectedFrame = frame;
                break;
            case MapClickPhase.MouseUp:
                request.UpInjectedFrame = frame;
                break;
        }
    }

    // Returns true once the gesture is complete: after the release plus its settle frames.
    private static bool AdvanceSettledPhase(MapClickRequest request, bool passThrough)
    {
        var frame = Time.frameCount;
        if (passThrough)
            return request.Phase == MapClickPhase.Settling && frame > request.PassThroughUntilFrame;

        switch (request.Phase)
        {
            case MapClickPhase.MouseDown:
                request.Phase = request.IsDrag ? MapClickPhase.MouseDrag : HoldOrRelease(request);
                break;
            case MapClickPhase.MouseDrag:
                request.Phase = HoldOrRelease(request);
                break;
            case MapClickPhase.MouseUp:
                request.Phase = MapClickPhase.Settling;
                break;
        }

        request.PhaseInjectedFrame = -1;
        request.PassThroughUntilFrame = frame + request.Options.SettleFrames;
        return false;
    }

    private static MapClickPhase HoldOrRelease(MapClickRequest request)
    {
        if (request.Options.HoldDurationMs <= 0)
            return MapClickPhase.MouseUp;

        request.HoldUntilTicks = unchecked(Environment.TickCount + request.Options.HoldDurationMs);
        return MapClickPhase.Hold;
    }

    private static void CancelPendingRequest()
    {
        lock (Sync)
        {
            if (_pendingRequest == null)
                return;

            var request = _pendingRequest;
            _pendingRequest = null;
            ReleasePointerOverride(request);
            request.Completion.TrySetCanceled();
        }
    }

    private static void CancelPendingKeyRequest()
    {
        lock (Sync)
        {
            if (_pendingKeyRequest == null)
                return;

            var request = _pendingKeyRequest;
            _pendingKeyRequest = null;
            request.Completion.TrySetCanceled();
        }
    }

    private static Event CreateInjectedEvent(MapClickRequest request, Event currentEvent)
    {
        var injectedEvent = currentEvent == null ? new Event() : new Event(currentEvent);
        injectedEvent.button = request.Options.Button;
        injectedEvent.clickCount = 1;
        SyntheticEvents.SetModifiers(injectedEvent, request.Options.Modifiers);
        injectedEvent.mousePosition = GetCurrentMousePosition(request);
        injectedEvent.delta = GetCurrentMouseDelta(request);
        var type = request.Phase switch
        {
            MapClickPhase.MouseDown => EventType.MouseDown,
            MapClickPhase.MouseDrag => EventType.MouseDrag,
            MapClickPhase.MouseUp => EventType.MouseUp,
            _ => EventType.Layout
        };
        // A hold frame only masks the real event; it keeps the real raw type that AdvancePhase observes.
        if (type == EventType.Layout)
            injectedEvent.type = type;
        else
            SyntheticEvents.SetType(injectedEvent, type);
        return injectedEvent;
    }

    private static Event CreateInjectedKeyEvent(KeyPressRequest request, Event currentEvent)
    {
        var injectedEvent = currentEvent == null ? new Event() : new Event(currentEvent);
        injectedEvent.button = 0;
        injectedEvent.clickCount = 0;
        SyntheticEvents.SetModifiers(injectedEvent, request.Modifiers);
        injectedEvent.keyCode = request.KeyCode;
        injectedEvent.character = request.Phase == KeyPressPhase.KeyDown ? request.Character : '\0';
        SyntheticEvents.SetType(injectedEvent, request.Phase == KeyPressPhase.KeyDown ? EventType.KeyDown : EventType.KeyUp);
        return injectedEvent;
    }

    private static void EnsurePointerState(MapClickRequest request)
    {
        var mousePosition = GetCurrentMousePosition(request);
        if (request.PointerToken == 0)
            request.PointerToken = RimBridgeVirtualPointer.PushTransientOverride(mousePosition);
        else
            RimBridgeVirtualPointer.UpdateTransientOverride(request.PointerToken, mousePosition);

        if (request.Settled)
        {
            // Keyed on the frames the down/up events were injected in, so the uninjected passes
            // of the same frame still read GetMouseButtonDown/Up, and the frames in between read
            // the button as held.
            var frame = Time.frameCount;
            RimBridgeVirtualPointer.SetSyntheticMouseState(
                request.Options.Button,
                mousePosition,
                buttonHeld: request.DownInjectedFrame >= 0 && request.UpInjectedFrame < 0,
                buttonDown: request.DownInjectedFrame == frame,
                buttonUp: request.UpInjectedFrame == frame);
            return;
        }

        var buttonHeld = request.Phase != MapClickPhase.MouseUp;
        var buttonDown = request.Phase == MapClickPhase.MouseDown && request.PhaseInjectedFrame < 0;
        var buttonUp = request.Phase == MapClickPhase.MouseUp && request.PhaseInjectedFrame < 0;
        RimBridgeVirtualPointer.SetSyntheticMouseState(
            request.Options.Button,
            mousePosition,
            buttonHeld,
            buttonDown,
            buttonUp);
    }

    private static List<FloatMenuOption> ExtractOptions(FloatMenu floatMenu)
    {
        return (FloatMenuOptionsField?.GetValue(floatMenu) as IEnumerable<FloatMenuOption>)?.ToList() ?? [];
    }

    private static int NormalizeTimeout(int timeoutMs, int holdDurationMs)
    {
        var baseTimeoutMs = timeoutMs <= 0 ? 2000 : timeoutMs;
        var holdAllowanceMs = holdDurationMs < 0 ? 0 : holdDurationMs;
        return Math.Max(baseTimeoutMs, holdAllowanceMs + 2000);
    }

    private static bool AdvancePhase(MapClickRequest request, EventType observedRawType)
    {
        if (request.Phase == MapClickPhase.MouseDown && request.PhaseInjectedFrame == Time.frameCount)
        {
            if (request.IsDrag)
            {
                request.Phase = MapClickPhase.MouseDrag;
            }
            else if (request.Options.HoldDurationMs > 0)
            {
                request.Phase = MapClickPhase.Hold;
                request.HoldUntilTicks = unchecked(Environment.TickCount + request.Options.HoldDurationMs);
            }
            else
            {
                request.Phase = MapClickPhase.MouseUp;
            }

            request.PhaseInjectedFrame = -1;
            return true;
        }

        if (request.Phase == MapClickPhase.MouseDrag && request.PhaseInjectedFrame == Time.frameCount)
        {
            if (request.Options.HoldDurationMs > 0)
            {
                request.Phase = MapClickPhase.Hold;
                request.HoldUntilTicks = unchecked(Environment.TickCount + request.Options.HoldDurationMs);
            }
            else
            {
                request.Phase = MapClickPhase.MouseUp;
            }

            request.PhaseInjectedFrame = -1;
            return true;
        }

        if (request.Phase == MapClickPhase.Hold)
        {
            if (observedRawType == EventType.Layout && unchecked(Environment.TickCount - request.HoldUntilTicks) >= 0)
                request.Phase = MapClickPhase.MouseUp;

            return true;
        }

        return request.Phase != MapClickPhase.MouseUp || request.PhaseInjectedFrame != Time.frameCount;
    }

    private static bool TryBuildCompletionResultFromOpenMenu(MapClickRequest request, out MapClickDispatchResult result)
    {
        result = null;

        var floatMenu = Find.WindowStack?.FloatMenu;
        if (floatMenu == null)
            return false;
        if (request.ScreenSpace && ReferenceEquals(floatMenu, request.MenuBefore))
            return false;

        floatMenu.vanishIfMouseDistant = false;
        var options = ExtractOptions(floatMenu);
        var snapshot = RimBridgeContextMenus.Store("ui_event", floatMenu, options, request.ClickCell, request.TargetLabel);
        result = new MapClickDispatchResult
        {
            Success = true,
            Snapshot = snapshot,
            GestureKind = request.IsDrag ? "drag" : "click",
            Message = BuildCompletionMessage(request.Options, request.IsDrag, menuRemainedOpen: true)
        };
        return true;
    }

    private static void ReleasePointerOverride(MapClickRequest request)
    {
        if (request == null || request.PointerToken == 0)
            return;

        RimBridgeVirtualPointer.PopTransientOverride(request.PointerToken);
        RimBridgeVirtualPointer.ReleaseSyntheticMouseState(request.Options.Button, GetCurrentMousePosition(request));
        request.PointerToken = 0;
    }

    private static Vector2 GetCurrentMousePosition(MapClickRequest request)
    {
        if (request.Settled)
            return request.IsDrag && request.DragInjectedFrame >= 0 ? request.EndScreenPositionInverted : request.ScreenPositionInverted;

        return request.Phase == MapClickPhase.MouseDrag || request.Phase == MapClickPhase.MouseUp || request.Phase == MapClickPhase.Hold && request.IsDrag
            ? request.EndScreenPositionInverted
            : request.ScreenPositionInverted;
    }

    private static Vector2 GetCurrentMouseDelta(MapClickRequest request)
    {
        return request.Phase == MapClickPhase.MouseDrag
            ? request.EndScreenPositionInverted - request.ScreenPositionInverted
            : Vector2.zero;
    }

    private static string BuildCompletionMessage(MapClickDispatchOptions options, bool isDrag, bool menuRemainedOpen)
    {
        var holdText = options.HoldDurationMs > 0 ? $" held for {options.HoldDurationMs}ms" : string.Empty;
        var gesture = isDrag ? "drag" : "click";
        if (menuRemainedOpen)
            return $"Dispatched a live {options.ButtonName}-{gesture}{holdText} through RimWorld's play UI and a context menu remained open.";

        return $"Dispatched a live {options.ButtonName}-{gesture}{holdText} through RimWorld's play UI. No context menu remained open after the {gesture}.";
    }
}

[HarmonyPatch(typeof(Root), nameof(Root.OnGUI))]
internal static class Root_OnGUI_MapClickInjection_Patch
{
    [HarmonyPriority(Priority.First)]
    public static void Prefix(ref RimBridgeMapClickInjector.RootInjectionState __state)
    {
        RimBridgeMapClickInjector.BeginRootOnGuiInjection(ref __state);
    }

    [HarmonyPriority(Priority.Last)]
    public static void Postfix(RimBridgeMapClickInjector.RootInjectionState __state)
    {
        RimBridgeMapClickInjector.EndRootOnGuiInjection(__state);
    }
}

[HarmonyPatch(typeof(GUIUtility), "BeginGUI")]
internal static class GUIUtility_BeginGUI_ScreenGestureInjection_Patch
{
    [HarmonyPriority(Priority.First)]
    public static void Prefix(int instanceID)
    {
        RimBridgeMapClickInjector.BeginGuiMasterEventInjection(instanceID);
    }
}

[HarmonyPatch(typeof(Window), nameof(Window.InnerWindowOnGUI))]
internal static class Window_InnerWindowOnGUI_ScreenGestureInjection_Patch
{
    [HarmonyPriority(Priority.First)]
    public static void Prefix(Window __instance, ref RimBridgeMapClickInjector.WindowInjectionState __state)
    {
        RimBridgeMapClickInjector.BeginWindowInjection(__instance, ref __state);
    }

    public static void Finalizer(RimBridgeMapClickInjector.WindowInjectionState __state)
    {
        RimBridgeMapClickInjector.EndWindowInjection(__state);
    }
}

[HarmonyPatch]
internal static class GuiClipChange_ScreenGestureInjection_Patch
{
    public static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        var guiClip = AccessTools.TypeByName("UnityEngine.GUIClip");
        var candidates = new System.Reflection.MethodBase[]
        {
            // The managed clip wrappers are tiny and may be inlined into callers, so the
            // GUI- and Widgets-level entry points are patched as well; a repeated reassert is
            // harmless.
            AccessTools.Method(guiClip, "Push"),
            AccessTools.Method(guiClip, "Pop"),
            AccessTools.Method(guiClip, "SetMatrix"),
            AccessTools.Method(typeof(GUI), nameof(GUI.BeginGroup), [typeof(Rect), typeof(GUIContent), typeof(GUIStyle), typeof(Vector2)]),
            AccessTools.Method(typeof(GUI), nameof(GUI.EndGroup)),
            AccessTools.Method(typeof(GUI), nameof(GUI.BeginClip), [typeof(Rect)]),
            AccessTools.Method(typeof(GUI), nameof(GUI.BeginClip), [typeof(Rect), typeof(Vector2), typeof(Vector2), typeof(bool)]),
            AccessTools.Method(typeof(GUI), nameof(GUI.EndClip)),
            AccessTools.Method(typeof(GUI), nameof(GUI.BeginScrollView), [typeof(Rect), typeof(Vector2), typeof(Rect), typeof(bool), typeof(bool), typeof(GUIStyle), typeof(GUIStyle), typeof(GUIStyle)]),
            AccessTools.Method(typeof(GUI), nameof(GUI.EndScrollView), [typeof(bool)]),
            AccessTools.Method(typeof(Widgets), nameof(Widgets.BeginGroup), [typeof(Rect)]),
            AccessTools.Method(typeof(Widgets), nameof(Widgets.EndGroup)),
            AccessTools.Method(typeof(Widgets), nameof(Widgets.BeginScrollView), [typeof(Rect), typeof(Vector2).MakeByRefType(), typeof(Rect), typeof(bool)]),
            AccessTools.Method(typeof(Widgets), nameof(Widgets.EndScrollView))
        };

        return candidates.Where(method => method != null).Distinct();
    }

    [HarmonyPriority(Priority.Last)]
    public static void Postfix()
    {
        RimBridgeMapClickInjector.ReassertWindowEvent();
    }
}

[HarmonyPatch(typeof(Event), nameof(Event.Use))]
internal static class Event_Use_ScreenGestureDiagnostics_Patch
{
    public static void Prefix(Event __instance)
    {
        RimBridgeMapClickInjector.NoteEventUsed(__instance);
    }
}

[HarmonyPatch(typeof(UIRoot_Play), nameof(UIRoot_Play.UIRootOnGUI))]
internal static class UIRoot_Play_UIRootOnGUI_MapClickInjection_Patch
{
    [HarmonyPriority(Priority.First)]
    public static void Prefix(ref RimBridgeMapClickInjector.InjectionState __state)
    {
        RimBridgeMapClickInjector.BeginUiRootInjection(ref __state);
    }

    [HarmonyPriority(Priority.Last)]
    public static void Postfix(RimBridgeMapClickInjector.InjectionState __state)
    {
        RimBridgeMapClickInjector.EndUiRootInjection(__state);
    }
}
