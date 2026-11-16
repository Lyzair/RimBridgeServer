using System;
using HarmonyLib;

namespace RimBridgeServer;

internal static class RimBridgeMultiplayerGuard
{
    private const string MultiplayerTypeName = "Multiplayer.Client.Multiplayer";

    public static bool InSession()
    {
        var mpType = AccessTools.TypeByName(MultiplayerTypeName);
        if (mpType == null)
            return false;

        try
        {
            return AccessTools.Property(mpType, "Client")?.GetValue(null) != null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Tool tag for a tool whose write is safe in a Multiplayer session only because Multiplayer
    // intercepts it and turns it into a sync command (a registered sync method, sync field, synced
    // designator or gizmo). The dispatcher refuses such a tool while ShouldSync is false.
    public const string SyncedWriteTag = "mp-synced-write";

    public static bool HasSyncedWriteTag(System.Collections.Generic.IEnumerable<string> tags)
    {
        if (tags == null)
            return false;
        foreach (var tag in tags)
        {
            if (string.Equals(tag?.Trim(), SyncedWriteTag, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    // Multiplayer's sync interception only works while Multiplayer.ShouldSync is true (in a session,
    // outside ticks and command execution, no long event, not reloading). The bridge pumps tool calls
    // every frame, also while a long event runs (MP's join point "MpCreatingJoinPoint", the autosave
    // "MpSaving", map generation) - and then a sync method runs its original body locally: the write
    // lands on this peer only. Returns a refusal message for a tool tagged SyncedWriteTag in that
    // window, null otherwise (no session, or syncing normally). When ShouldSync cannot be read the
    // call is let through, as before this gate.
    public static string SyncUnavailableRefusal(string toolName)
    {
        var mpType = AccessTools.TypeByName(MultiplayerTypeName);
        if (mpType == null)
            return null;

        try
        {
            if (AccessTools.Property(mpType, "Client")?.GetValue(null) == null)
                return null;
            if (AccessTools.Property(mpType, "ShouldSync")?.GetValue(null) is not bool shouldSync || shouldSync)
                return null;

            string why;
            if (Verse.LongEventHandler.AnyEventNowOrWaiting)
                why = "RimWorld is running a long event (a Multiplayer join point or autosave, map generation, a load)";
            else if (AccessTools.Field(mpType, "reloading")?.GetValue(null) is true)
                why = "Multiplayer is reloading the game";
            else if (Verse.Current.ProgramState != Verse.ProgramState.Playing)
                why = "no game is playing yet";
            else
                why = "Multiplayer is ticking or executing commands";

            return $"Refused: a multiplayer session is active but Multiplayer is not syncing commands right now ({why}). " +
                   $"{toolName} relies on Multiplayer turning its write into a sync command; now it would apply on this " +
                   "instance only and desync. Nothing was changed - retry in a few seconds.";
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static object SyncUnavailableResult(string refusal)
        => new { success = false, refused = true, retryable = true, message = refusal };

    public static string Refusal(string toolName, string what)
        => $"Refused: a multiplayer session is active and {toolName} {what}. The object would exist " +
           "on this instance only, carrying a multiplayer-local id no other client can resolve, and " +
           "the next synced action referencing it would throw on every client.";
}
