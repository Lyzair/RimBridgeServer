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

    public static string Refusal(string toolName, string what)
        => $"Refused: a multiplayer session is active and {toolName} {what}. The object would exist " +
           "on this instance only, carrying a multiplayer-local id no other client can resolve, and " +
           "the next synced action referencing it would throw on every client.";
}
