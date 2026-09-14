using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using LudeonTK;
using Verse;

namespace RimBridgeServer;

internal static class RimBridgeDebugActionIndex
{
    internal enum WarmupState
    {
        Disabled,
        Pending,
        BuildingGraph,
        ExpandingTree,
        Ready,
        Failed
    }

    private const string CommandLineKey = "rimbridge-warm-debug-index";

    private static readonly object Sync = new();
    private static readonly Stopwatch SliceClock = new();

    private static WarmupState _state = WarmupState.Pending;
    private static List<DebugActionNode> _frontier;
    private static List<int> _frontierDepths;
    private static Dictionary<string, DebugActionNode> _nodesByPath;
    private static List<DebugActionNode> _orderedNodes;
    private static DebugActionNode _indexedRootNode;
    private static HashSet<string> _seenPaths;
    private static long _warmupElapsedMilliseconds;
    private static int _sliceCount;
    private static string _failureMessage;
    private static bool? _commandLineOverride;
    private static Game _indexedGame;
    private static string _cacheKey;
    private static string _source;
    private static List<RimBridgeDebugActionCache.Entry> _entries;
    private static RimBridgeDebugActionCache.Payload _loadedPayload;
    private static bool _cacheDiscarded;
    [ThreadStatic]
    private static bool _expandingSlice;
    private static int _skippedNodeCount;

    public static bool IsExpandingSlice => _expandingSlice;

    public static WarmupState State
    {
        get
        {
            lock (Sync)
                return _state;
        }
    }

    public static bool IsReady
    {
        get
        {
            lock (Sync)
                return IsIndexUsableLocked();
        }
    }

    public static void Begin(bool ignoreCache = false)
    {
        lock (Sync)
        {
            if (ignoreCache)
                DiscardCacheFileLocked();

            if (!IsWarmupEnabled())
            {
                _state = WarmupState.Disabled;
                return;
            }

            ResetLocked();

            if (TryAdoptCacheLocked())
                return;

            _state = WarmupState.BuildingGraph;
        }
    }

    private static void DiscardCacheFileLocked()
    {
        try
        {
            RimBridgeDebugActionCache.Delete(_cacheKey ?? RimBridgeDebugActionCache.ComputeKey());
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimBridge] Could not delete the debug-action index cache: {ex.Message}");
        }

        _cacheDiscarded = true;
    }

    private static bool TryAdoptCacheLocked()
    {
        if (_cacheDiscarded)
        {
            _cacheDiscarded = false;
            try
            {
                _cacheKey = RimBridgeDebugActionCache.ComputeKey();
            }
            catch (Exception)
            {
                _cacheKey = null;
            }

            return false;
        }

        try
        {
            _cacheKey = RimBridgeDebugActionCache.ComputeKey();
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimBridge] Could not compute the debug-action cache key: {ex.Message}");
            _cacheKey = null;
            return false;
        }

        var payload = RimBridgeDebugActionCache.TryLoad(_cacheKey);
        if (payload == null)
            return false;

        _entries = payload.Entries;
        _loadedPayload = payload;
        _source = "cache";
        _state = WarmupState.Ready;
        Log.Message($"[RimBridge] Debug-action index restored from cache: {_entries.Count} entries, key {_cacheKey}, originally built in {payload.BuildElapsedMs}ms.");
        return true;
    }

    public static void OnSettingsChanged()
    {
        lock (Sync)
        {
            if (!IsWarmupEnabled())
            {
                if (_state is WarmupState.BuildingGraph or WarmupState.ExpandingTree or WarmupState.Pending)
                    _state = WarmupState.Disabled;
                return;
            }

            if (_state is WarmupState.Disabled or WarmupState.Failed)
            {
                ResetLocked();
                _state = WarmupState.BuildingGraph;
            }
        }
    }

    public static void Pump()
    {
        lock (Sync)
        {
            if (_state == WarmupState.Ready
                && !IsCacheBackedLocked()
                && !ReferenceEquals(_indexedGame, Current.Game)
                && IsWarmupEnabled())
            {
                ResetLocked();
                _state = WarmupState.BuildingGraph;
            }

            if (_state != WarmupState.BuildingGraph && _state != WarmupState.ExpandingTree)
                return;
        }

        if (!PlayDataLoader.Loaded || LongEventHandler.AnyEventNowOrWaiting || Find.UIRoot == null)
            return;

        if (Current.ProgramState != ProgramState.Playing || Current.Game == null)
            return;

        var budget = RimBridgeSettings.ClampSliceBudget(
            RimBridgeServerMod.Settings?.debugActionIndexSliceBudgetMilliseconds
            ?? RimBridgeSettings.DefaultDebugActionIndexSliceBudgetMilliseconds);

        SliceClock.Restart();
        var completed = false;
        var indexedNodeCount = 0;

        try
        {
            lock (Sync)
            {
                _sliceCount++;

                if (_state == WarmupState.BuildingGraph)
                {
                    DiscardStaleGraphLocked();
                    Dialog_Debug.TrySetupNodeGraph();
                    SeedFrontierLocked();
                    _state = WarmupState.ExpandingTree;
                }

                while (_frontier.Count > 0 && SliceClock.ElapsedMilliseconds < budget)
                    ExpandNextLocked();

                if (_frontier.Count == 0)
                {
                    _state = WarmupState.Ready;
                    _source = "expansion";
                    _frontier = null;
                    _frontierDepths = null;
                    _seenPaths = null;
                    completed = true;
                    indexedNodeCount = _orderedNodes.Count;
                    _entries = BuildEntriesLocked();
                    if (!string.IsNullOrEmpty(_cacheKey))
                    {
                        RimBridgeDebugActionCache.Save(
                            _cacheKey,
                            _entries,
                            _warmupElapsedMilliseconds,
                            RimBridgeServerMod.Settings?.debugActionIndexMaxDepth ?? 0);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            lock (Sync)
            {
                _state = WarmupState.Failed;
                _failureMessage = ex.Message;
                _frontier = null;
                _frontierDepths = null;
                _seenPaths = null;
            }

            Log.Warning($"[RimBridge] Debug-action index warm-up failed; falling back to on-demand expansion: {ex}");
        }
        finally
        {
            SliceClock.Stop();
            lock (Sync)
                _warmupElapsedMilliseconds += SliceClock.ElapsedMilliseconds;
        }

        if (!completed)
            return;

        long elapsed;
        int slices;
        lock (Sync)
        {
            elapsed = _warmupElapsedMilliseconds;
            slices = _sliceCount;
        }

        Log.Message($"[RimBridge] Debug-action index ready: {indexedNodeCount} nodes in {elapsed}ms across {slices} frames.");
        RimBridgeEventRelay.PublishDebugActionIndexReady(indexedNodeCount, elapsed, slices);
    }

    public static bool TryGetOrderedNodes(out List<DebugActionNode> nodes)
    {
        lock (Sync)
        {
            if (!IsIndexUsableLocked())
            {
                nodes = null;
                return false;
            }

            nodes = _orderedNodes;
            return true;
        }
    }

    public static bool TryGetNode(string path, out DebugActionNode node)
    {
        lock (Sync)
        {
            if (!IsIndexUsableLocked() || string.IsNullOrWhiteSpace(path))
            {
                node = null;
                return false;
            }

            return _nodesByPath.TryGetValue(path, out node);
        }
    }

    public static object StatusResponse()
    {
        lock (Sync)
        {
            return new
            {
                success = true,
                enabled = IsWarmupEnabled(),
                state = _state.ToString(),
                ready = _state == WarmupState.Ready,
                indexedNodeCount = _orderedNodes?.Count ?? 0,
                pendingNodeCount = _frontier?.Count ?? 0,
                skippedNodeCount = _skippedNodeCount,
                warmupElapsedMs = _warmupElapsedMilliseconds,
                sliceCount = _sliceCount,
                source = _source,
                cacheKey = _cacheKey,
                cachePath = string.IsNullOrEmpty(_cacheKey) ? null : RimBridgeDebugActionCache.CachePath(_cacheKey),
                cacheBuiltAtUtc = _loadedPayload?.BuiltAtUtc,
                cacheBuildElapsedMs = _loadedPayload?.BuildElapsedMs,
                entryCount = _entries?.Count ?? 0,
                maxDepth = RimBridgeServerMod.Settings?.debugActionIndexMaxDepth ?? 0,
                sliceBudgetMs = RimBridgeSettings.ClampSliceBudget(
                    RimBridgeServerMod.Settings?.debugActionIndexSliceBudgetMilliseconds
                    ?? RimBridgeSettings.DefaultDebugActionIndexSliceBudgetMilliseconds),
                commandLineOverride = ResolveCommandLineOverride(),
                failure = _failureMessage
            };
        }
    }

    public static string DescribeStatusForSettings()
    {
        lock (Sync)
        {
            return _state switch
            {
                WarmupState.Ready => $"Indexed {_orderedNodes?.Count ?? 0} debug actions in {_warmupElapsedMilliseconds} ms.",
                WarmupState.ExpandingTree => $"Indexing: {_orderedNodes?.Count ?? 0} done, {_frontier?.Count ?? 0} queued.",
                WarmupState.BuildingGraph => "Building the debug-action graph.",
                WarmupState.Failed => $"Warm-up failed: {_failureMessage}",
                WarmupState.Disabled => "Warm-up disabled; debug-action tools expand the tree on first use.",
                _ => "Warm-up starts once a game is running."
            };
        }
    }

    public static bool IsWarmupEnabled()
    {
        var commandLineOverride = ResolveCommandLineOverride();
        if (commandLineOverride.HasValue)
            return commandLineOverride.Value;

        return RimBridgeServerMod.Settings?.warmDebugActionIndex ?? true;
    }

    private static bool? ResolveCommandLineOverride()
    {
        if (_commandLineOverride.HasValue)
            return _commandLineOverride.Value;

        var prefix = "-" + CommandLineKey + "=";
        foreach (var arg in Environment.GetCommandLineArgs())
        {
            if (!arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var value = arg.Substring(prefix.Length).Trim();
            if (value.EqualsIgnoreCase("off") || value.EqualsIgnoreCase("false") || value == "0")
                _commandLineOverride = false;
            else if (value.EqualsIgnoreCase("on") || value.EqualsIgnoreCase("true") || value == "1")
                _commandLineOverride = true;
            else
                Log.Warning($"[RimBridge] Ignoring {prefix}{value}: expected on/off.");

            break;
        }

        return _commandLineOverride;
    }

    private static bool IsCacheBackedLocked()
    {
        return string.Equals(_source, "cache", StringComparison.Ordinal);
    }

    private static bool IsIndexUsableLocked()
    {
        return _state == WarmupState.Ready
            && string.Equals(_source, "expansion", StringComparison.Ordinal)
            && ReferenceEquals(_indexedRootNode, Dialog_Debug.rootNode)
            && ReferenceEquals(_indexedGame, Current.Game);
    }

    private static void ResetLocked()
    {
        _frontier = new List<DebugActionNode>();
        _frontierDepths = new List<int>();
        _nodesByPath = new Dictionary<string, DebugActionNode>(StringComparer.Ordinal);
        _orderedNodes = new List<DebugActionNode>();
        _seenPaths = new HashSet<string>(StringComparer.Ordinal);
        _indexedRootNode = null;
        _indexedGame = null;
        _warmupElapsedMilliseconds = 0;
        _sliceCount = 0;
        _skippedNodeCount = 0;
        _failureMessage = null;
        _source = null;
        _entries = null;
        _loadedPayload = null;
    }

    private static void DiscardStaleGraphLocked()
    {
        if (ReferenceEquals(_indexedGame, Current.Game))
            return;

        Dialog_Debug.rootNode = null;
        Dialog_Debug.roots?.Clear();
    }

    private static void SeedFrontierLocked()
    {
        _indexedRootNode = Dialog_Debug.rootNode;
        _indexedGame = Current.Game;

        var roots = Dialog_Debug.roots?
            .Where(entry => entry.Value != null)
            .Select(entry => entry.Value)
            .ToList()
            ?? [];

        for (var i = roots.Count - 1; i >= 0; i--)
        {
            _frontier.Add(roots[i]);
            _frontierDepths.Add(0);
        }
    }

    private static void ExpandNextLocked()
    {
        var node = _frontier[_frontier.Count - 1];
        var depth = _frontierDepths[_frontierDepths.Count - 1];
        _frontier.RemoveAt(_frontier.Count - 1);
        _frontierDepths.RemoveAt(_frontierDepths.Count - 1);
        if (node == null)
            return;

        var maxDepth = RimBridgeServerMod.Settings?.debugActionIndexMaxDepth ?? 0;
        if (maxDepth > 0 && depth >= maxDepth)
        {
            RecordLocked(node);
            return;
        }

        Exception expansionFailure = null;
        try
        {
            _expandingSlice = true;
            node.TrySetupChildren();
            node.TrySort();
        }
        catch (Exception ex)
        {
            expansionFailure = ex;
        }
        finally
        {
            _expandingSlice = false;
        }

        if (expansionFailure != null)
        {
            _skippedNodeCount++;
            Log.Warning($"[RimBridge] Skipped debug-action node '{node.label}' while indexing: {expansionFailure.Message}");
            return;
        }

        RecordLocked(node);

        if (node.children == null)
            return;

        for (var i = node.children.Count - 1; i >= 0; i--)
        {
            var child = node.children[i];
            if (child == null)
                continue;

            _frontier.Add(child);
            _frontierDepths.Add(depth + 1);
        }
    }

    private static List<RimBridgeDebugActionCache.Entry> BuildEntriesLocked()
    {
        var entries = new List<RimBridgeDebugActionCache.Entry>(_orderedNodes.Count);
        foreach (var node in _orderedNodes)
        {
            entries.Add(new RimBridgeDebugActionCache.Entry
            {
                Path = node.Path,
                Label = node.label,
                Category = node.category,
                ActionType = node.actionType.ToString(),
                HasChildren = node.children != null && node.children.Count > 0
            });
        }

        return entries;
    }

    public static bool TryGetSearchEntries(out List<RimBridgeDebugActionCache.Entry> entries)
    {
        lock (Sync)
        {
            if (_state == WarmupState.Ready && _entries != null && _entries.Count > 0)
            {
                entries = _entries;
                return true;
            }

            entries = null;
            return false;
        }
    }

    /// <summary>
    /// Drops a cache whose contents no longer describe the running game and schedules a rebuild.
    /// Called when enough cached paths fail to resolve that the cache cannot be trusted.
    /// </summary>
    public static void InvalidateCache()
    {
        lock (Sync)
        {
            if (!IsCacheBackedLocked())
                return;

            if (!string.IsNullOrEmpty(_cacheKey))
                RimBridgeDebugActionCache.Delete(_cacheKey);

            ResetLocked();
            _state = IsWarmupEnabled() ? WarmupState.BuildingGraph : WarmupState.Disabled;
        }
    }

    public static bool IsCacheBacked
    {
        get
        {
            lock (Sync)
                return string.Equals(_source, "cache", StringComparison.Ordinal);
        }
    }

    private static void RecordLocked(DebugActionNode node)
    {
        var path = node.Path?.Trim();
        if (string.IsNullOrWhiteSpace(path) || !_seenPaths.Add(path))
            return;

        _orderedNodes.Add(node);
        _nodesByPath[path] = node;
    }
}
