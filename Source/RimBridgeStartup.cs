using System;
using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Reflection;
using Lib.GAB.Server;
using LudeonTK;
using UnityEngine;
using Verse;

namespace RimBridgeServer;

internal static class RimBridgeStartup
{
    private static readonly object Sync = new();
    private static bool _modConstructed;
    private static bool _runtimeReady;
    private static bool _started;
    private static GabpServer _server;
    private static RimBridgeAttentionPublisher _attentionPublisher;

    public static void OnModConstructed()
    {
        lock (Sync)
        {
            _modConstructed = true;
        }
    }

    public static void OnRuntimeReady()
    {
        var shouldLog = false;
        var shouldApplyRuntimeReadyPatches = false;
        var alreadyStarted = false;

        lock (Sync)
        {
            if (!_runtimeReady)
            {
                _runtimeReady = true;
                shouldLog = true;
                shouldApplyRuntimeReadyPatches = true;
            }

            alreadyStarted = _started;
        }

        if (shouldLog && RimBridgeStartupTiming.IsVerbose())
        {
            Log.Message(alreadyStarted
                ? "[RimBridge] Play-data load complete; bridge services are already available."
                : "[RimBridge] Startup conditions satisfied after play-data load; initializing bridge services.");
        }

        if (shouldApplyRuntimeReadyPatches)
        {
            using (RimBridgeStartupTiming.Phase("late-input-patches"))
                RimBridgeVirtualPointer.ApplyLateInputPatches();
        }

        TryStart();
    }

    public static void RegisterExtensionTools(GabpServer server)
    {
        if (server == null)
            throw new ArgumentNullException(nameof(server));

        foreach (var tool in RimBridgeCapabilities.ExtensionTools)
        {
            if (server.Tools.HasTool(tool.Alias))
                continue;

            server.Tools.RegisterTool(
                tool.Alias,
                parameters => TaskShim.FromResult<object>(LegacyToolExecution.InvokeAlias(tool.Alias, ReflectedCapabilityBinding.NormalizeInvocationArguments(parameters))),
                tool.ToolInfo);
        }
    }

    private static void TryStart()
    {
        lock (Sync)
        {
            if (!_modConstructed || !_runtimeReady || _started)
                return;

            _started = true;
        }

        try
        {
            using (RimBridgeStartupTiming.Phase("bridge-start.total"))
            {
                using (RimBridgeStartupTiming.Phase("capabilities.initialize"))
                    RimBridgeCapabilities.Initialize();
                using (RimBridgeStartupTiming.Phase("logs.initialize"))
                    RimBridgeLogs.Initialize(RimBridgeCapabilities.LogJournal);
                // Automation wants a game that keeps running unfocused and shows its tick rate. Only a GABS launch
                // changes these player-visible settings; a player who just has the mod installed keeps their own.
                var usingGabsConfig = Lib.GAB.Gabp.IsRunningUnderGabs();
                if (usingGabsConfig)
                {
                    using (RimBridgeStartupTiming.Phase("application.run-in-background"))
                        Application.runInBackground = true;
                    using (RimBridgeStartupTiming.Phase("debug.playback-defaults"))
                    {
                        typeof(DebugViewSettings)
                            .GetField("showTpsCounter", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                            ?.SetValue(null, true);
                    }
                }
                // TickManager.UltraSpeedBoost is left alone here: it changes speed 4 for normal play too
                // (and for mods that mirror vanilla's boost branch). Playback tools enable it per run.

                using (RimBridgeStartupTiming.Phase("debug.warm-action-node-graph"))
                {
                    // Dialog_Debug.TrySetupNodeGraph() is memoized (no-op after the first call), but
                    // its first call reflects DebugActionAttribute over GenTypes.AllTypes - every type in
                    // every loaded assembly - to build the whole debug-action tree. With a large modlist
                    // that scan alone has been observed to take 30s-160s. Left lazy, that cost lands on
                    // whichever rimworld/*debug_action* tool call happens to touch it first during live
                    // play, which looks indistinguishable from the bridge hanging. Paying it here instead,
                    // synchronously on the main thread (some DebugAction methods returning DebugActionNode
                    // are invoked immediately by the scan and may touch Unity APIs, so this cannot be
                    // pushed to a background thread), folds it into mod startup where RimBridgeStartupTiming
                    // already reports it as a normal phase.
                    try
                    {
                        Dialog_Debug.TrySetupNodeGraph();
                    }
                    catch (Exception ex)
                    {
                        Log.Warning($"[RimBridge] Debug-action node graph warm-up failed (non-fatal - the first debug-action tool call will pay this cost instead): {ex}");
                    }
                }

                RimBridgeTools tools;
                using (RimBridgeStartupTiming.Phase("tools.construct"))
                    tools = new RimBridgeTools();

                var version = typeof(RimBridgeServerMod).Assembly.GetName().Version?.ToString() ?? "0.1.0.0";
                var builder = Lib.GAB.Gabp.CreateServer();
                using (RimBridgeStartupTiming.Phase("gabp.builder.configure"))
                {
                    builder = builder
                        .UseAppInfo("RimBridgeServer", version)
                        .UseGabsEnvironmentIfAvailable();

                    var portArg = CommandLineValue("gabp-port");
                    if (!string.IsNullOrEmpty(portArg))
                    {
                        if (int.TryParse(portArg, out var portOverride) && portOverride > 0 && portOverride <= 65535)
                            builder = builder.UsePort(portOverride);
                        else
                            Log.Warning($"[RimBridge] Ignoring -gabp-port={portArg}: not a port number between 1 and 65535");
                    }

                    var tokenArg = CommandLineValue("gabp-token");
                    if (!string.IsNullOrEmpty(tokenArg))
                        builder = builder.UseToken(tokenArg);
                }

                using (RimBridgeStartupTiming.Phase("gabp.server.build"))
                {
                    _server = builder
                        .UsePortIfNotSet(usingGabsConfig ? 5174 : ChooseStandalonePort(5174))
                        .EnableAttentionSupport()
                        .Build();
                }

                using (RimBridgeStartupTiming.Phase("tools.register-core"))
                    _server.Tools.RegisterToolsFromInstance(tools);
                using (RimBridgeStartupTiming.Phase("tools.register-extensions"))
                    RegisterExtensionTools(_server);
                using (RimBridgeStartupTiming.Phase("event-relay.initialize"))
                    RimBridgeEventRelay.Initialize(_server.Events, RimBridgeCapabilities.Journal, RimBridgeCapabilities.LogJournal);
                using (RimBridgeStartupTiming.Phase("attention.initialize"))
                    _attentionPublisher = new RimBridgeAttentionPublisher(_server.Attention, RimBridgeCapabilities.Journal, RimBridgeCapabilities.LogJournal);
                using (RimBridgeStartupTiming.Phase("sdk.companion-events"))
                    RimBridgeServer.Sdk.RimBridge.SetEvents(new RimBridgeCompanionEvents(_server.Events, _server.Attention));

                var serverStartElapsedMs = RimBridgeStartupTiming.ElapsedMilliseconds;
                using (RimBridgeStartupTiming.Phase("gabp.server.start-submit"))
                {
                    _server.StartAsync().ContinueWith(task =>
                    {
                        RimBridgeStartupTiming.LogCompletedPhase("gabp.server.start-async", serverStartElapsedMs);
                        if (task.IsFaulted)
                        {
                            Log.Error($"[RimBridge] Failed to start server: {task.Exception}");
                            return;
                        }

                        if (usingGabsConfig)
                        {
                            Log.Message($"[RimBridge] GABP server connected to GABS on port {_server.Port}");
                        }
                        else
                        {
                            Log.Message($"[RimBridge] GABP server running standalone on port {_server.Port}");
                            Log.Message($"[RimBridge] Bridge token: {_server.Token}");
                        }
                    });
                }
            }
        }
        catch (Exception ex)
        {
            lock (Sync)
            {
                _started = false;
            }

            Log.Error($"[RimBridge] STARTUP_INIT_FAILURE: {ex}");
            Log.Error($"[RimBridge] Failed to initialize server: {ex}");
        }
    }

    private static string CommandLineValue(string key)
    {
        var prefix = "-" + key + "=";
        foreach (var arg in Environment.GetCommandLineArgs())
        {
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return arg.Substring(prefix.Length);
        }

        return null;
    }

    private static class TaskShim
    {
        public static System.Threading.Tasks.Task<T> FromResult<T>(T value)
        {
            return System.Threading.Tasks.Task.FromResult(value);
        }
    }

    // Standalone clients read the port from the log. When another process, often a second game instance,
    // already holds the preferred port, take a free loopback port instead of failing to start.
    private static int ChooseStandalonePort(int preferredPort)
    {
        foreach (var port in new[] { preferredPort, 0 })
        {
            try
            {
                var probe = new TcpListener(IPAddress.Loopback, port);
                probe.Start();
                var chosen = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                return chosen;
            }
            catch (SocketException)
            {
            }
        }

        return preferredPort;
    }
}

internal static class RimBridgeStartupTiming
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    public static long ElapsedMilliseconds => Clock.ElapsedMilliseconds;

    public static IDisposable Phase(string name)
    {
        return new PhaseScope(name, Clock.ElapsedMilliseconds);
    }

    public static void LogCompletedPhase(string name, long startedElapsedMilliseconds)
    {
        if (!IsVerbose())
            return;

        var ended = Clock.ElapsedMilliseconds;
        Log.Warning($"[RimBridge] STARTUP_TIMING phase={name} durationMs={ended - startedElapsedMilliseconds} elapsedMs={ended}");
    }

    // Routine startup diagnostics only go to the log when the player enabled verbose logging.
    internal static bool IsVerbose()
    {
        try
        {
            return Prefs.LogVerbose;
        }
        catch
        {
            return false;
        }
    }

    private sealed class PhaseScope : IDisposable
    {
        private readonly string _name;
        private readonly long _startedElapsedMilliseconds;
        private bool _disposed;

        public PhaseScope(string name, long startedElapsedMilliseconds)
        {
            _name = string.IsNullOrWhiteSpace(name) ? "unknown" : name;
            _startedElapsedMilliseconds = startedElapsedMilliseconds;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            LogCompletedPhase(_name, _startedElapsedMilliseconds);
        }
    }
}
