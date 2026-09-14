using System;
using UnityEngine;
using Verse;

namespace RimBridgeServer;

public class RimBridgeSettings : ModSettings
{
    public const int MinimumDebugActionIndexSliceBudgetMilliseconds = 1;
    public const int MaximumDebugActionIndexSliceBudgetMilliseconds = 100;
    public const int DefaultDebugActionIndexSliceBudgetMilliseconds = 8;
    public const int DefaultDebugActionIndexMaxDepth = 3;
    public const int MaximumDebugActionIndexMaxDepth = 12;

    public bool warmDebugActionIndex = true;
    public int debugActionIndexSliceBudgetMilliseconds = DefaultDebugActionIndexSliceBudgetMilliseconds;
    public int debugActionIndexMaxDepth = DefaultDebugActionIndexMaxDepth;

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref warmDebugActionIndex, "warmDebugActionIndex", defaultValue: true);
        Scribe_Values.Look(
            ref debugActionIndexSliceBudgetMilliseconds,
            "debugActionIndexSliceBudgetMilliseconds",
            DefaultDebugActionIndexSliceBudgetMilliseconds);
        Scribe_Values.Look(ref debugActionIndexMaxDepth, "debugActionIndexMaxDepth", DefaultDebugActionIndexMaxDepth);
        debugActionIndexSliceBudgetMilliseconds = ClampSliceBudget(debugActionIndexSliceBudgetMilliseconds);
        debugActionIndexMaxDepth = Mathf.Clamp(debugActionIndexMaxDepth, 0, MaximumDebugActionIndexMaxDepth);
    }

    public static int ClampSliceBudget(int milliseconds)
    {
        return Mathf.Clamp(
            milliseconds,
            MinimumDebugActionIndexSliceBudgetMilliseconds,
            MaximumDebugActionIndexSliceBudgetMilliseconds);
    }

    public void DoWindowContents(Rect inRect)
    {
        var listing = new Listing_Standard();
        listing.Begin(inRect);

        var previousWarm = warmDebugActionIndex;
        listing.CheckboxLabeled(
            "Warm the debug-action index during load",
            ref warmDebugActionIndex,
            "Builds and indexes RimWorld's full debug-action tree in small slices after the game finishes loading, so the bridge's debug-action tools answer immediately instead of paying that cost on their first call. Turn this off to keep the original lazy behaviour.");

        if (previousWarm != warmDebugActionIndex)
            RimBridgeDebugActionIndex.OnSettingsChanged();

        listing.Gap();

        if (warmDebugActionIndex)
        {
            listing.Label(
                $"Frame budget: {debugActionIndexSliceBudgetMilliseconds} ms",
                tooltip: "How much time each frame may be spent expanding the debug-action tree while the warm-up runs. Lower values finish later but disturb the frame rate less.");
            debugActionIndexSliceBudgetMilliseconds = ClampSliceBudget(Mathf.RoundToInt(listing.Slider(
                debugActionIndexSliceBudgetMilliseconds,
                MinimumDebugActionIndexSliceBudgetMilliseconds,
                MaximumDebugActionIndexSliceBudgetMilliseconds)));

            listing.Gap();
            listing.Label(
                debugActionIndexMaxDepth <= 0 ? "Depth limit: none (expands everything)" : $"Depth limit: {debugActionIndexMaxDepth}",
                tooltip: "How deep to expand the debug-action tree. Some debug actions build their children by running game logic - the quest menus test-run every quest script - so a broken mod can log errors while the tree is expanded. Limiting the depth avoids the deepest of those at the cost of leaving deep actions out of the index.");
            debugActionIndexMaxDepth = Mathf.Clamp(
                Mathf.RoundToInt(listing.Slider(debugActionIndexMaxDepth, 0, MaximumDebugActionIndexMaxDepth)),
                0,
                MaximumDebugActionIndexMaxDepth);

            listing.Gap();
            listing.Label(RimBridgeDebugActionIndex.DescribeStatusForSettings());
        }

        listing.End();
    }
}
