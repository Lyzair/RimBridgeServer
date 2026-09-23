using System;
using RimBridgeServer.Core;
using UnityEngine;

namespace RimBridgeServer;

internal static class RimBridgeLogs
{
    private static LogJournal _journal;

    public static void Initialize(LogJournal journal)
    {
        if (_journal != null)
            return;

        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        Application.logMessageReceivedThreaded += HandleLogMessage;
    }

    private static void HandleLogMessage(string condition, string stackTrace, LogType type)
    {
        if (string.IsNullOrWhiteSpace(stackTrace) && type != LogType.Log)
            stackTrace = CaptureCallerStackTrace();

        _journal?.Record(MapLevel(type), condition, stackTrace, source: "unity");
    }

    private static string CaptureCallerStackTrace()
    {
        string trace;
        try
        {
            trace = StackTraceUtility.ExtractStackTrace();
        }
        catch
        {
            return string.Empty;
        }

        if (string.IsNullOrEmpty(trace))
            return string.Empty;

        var lines = trace.Split('\n');
        var start = 0;
        while (start < lines.Length && IsLoggingFrame(lines[start]))
            start++;

        return string.Join("\n", lines, start, lines.Length - start).TrimEnd();
    }

    private static bool IsLoggingFrame(string frame)
    {
        return frame.StartsWith("UnityEngine.", StringComparison.Ordinal)
            || frame.StartsWith(typeof(RimBridgeLogs).FullName + ":", StringComparison.Ordinal);
    }

    private static string MapLevel(LogType type)
    {
        return type switch
        {
            LogType.Warning => "warning",
            LogType.Error => "error",
            LogType.Assert => "error",
            LogType.Exception => "fatal",
            _ => "info"
        };
    }
}
