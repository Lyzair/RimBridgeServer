using System;
using UnityEngine;
using Verse;

namespace RimBridgeServer;

public class RimBridgeServerMod : Mod
{
    public static RimBridgeSettings Settings { get; private set; }

    public RimBridgeServerMod(ModContentPack content)
        : base(content)
    {
        try
        {
            using (RimBridgeStartupTiming.Phase("mod-constructor.total"))
            {
                using (RimBridgeStartupTiming.Phase("settings.load"))
                    Settings = GetSettings<RimBridgeSettings>();
                using (RimBridgeStartupTiming.Phase("harmony.startup-patches"))
                    RimBridgePatches.Apply();
                using (RimBridgeStartupTiming.Phase("startup.on-mod-constructed"))
                    RimBridgeStartup.OnModConstructed();
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[RimBridge] STARTUP_INIT_FAILURE: {ex}");
            Log.Error($"[RimBridge] Failed to initialize server: {ex}");
        }
    }

    public override string SettingsCategory()
    {
        return "RimBridge Server";
    }

    public override void DoSettingsWindowContents(Rect inRect)
    {
        Settings?.DoWindowContents(inRect);
    }
}
