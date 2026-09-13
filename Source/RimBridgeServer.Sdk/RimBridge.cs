using System;
using System.Threading.Tasks;

namespace RimBridgeServer.Sdk;

public static class RimBridge
{
    private static readonly object Sync = new();
    private static IRimBridgeHost _host;
    private static IRimBridgeEvents _events;

    public static bool IsReady
    {
        get
        {
            lock (Sync)
            {
                return _host != null;
            }
        }
    }

    public static IRimBridgeContext Current => Host.Current;

    public static IRimBridgeToolClient Tools => Current.Tools;

    public static IRimBridgeGameClock Game => Current.Game;

    public static IRimBridgeMainThread MainThread => Current.MainThread;

    public static IRimBridgeEvents Events
    {
        get
        {
            lock (Sync)
            {
                return _events ?? InertEvents.Instance;
            }
        }
    }

    public static void SetHost(IRimBridgeHost host)
    {
        lock (Sync)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }
    }

    public static void ClearHost()
    {
        lock (Sync)
        {
            _host = null;
        }
    }

    public static void SetEvents(IRimBridgeEvents events)
    {
        lock (Sync)
        {
            _events = events ?? throw new ArgumentNullException(nameof(events));
        }
    }

    public static void ClearEvents()
    {
        lock (Sync)
        {
            _events = null;
        }
    }

    private static IRimBridgeHost Host
    {
        get
        {
            lock (Sync)
            {
                return _host ?? throw new RimBridgeNotReadyException();
            }
        }
    }
}

public sealed class RimBridgeNotReadyException : InvalidOperationException
{
    public RimBridgeNotReadyException()
        : base("RimBridgeServer SDK host is not ready. Use the SDK from inside a RimBridge companion tool invocation, or wait until RimBridgeServer has completed companion registration.")
    {
    }
}

internal sealed class InertEvents : IRimBridgeEvents
{
    public static readonly InertEvents Instance = new();

    public bool IsReady => false;

    public bool AttentionEnabled => false;

    public void RegisterChannel(string channel, string description = null)
    {
    }

    public int SubscriberCount(string channel)
    {
        return 0;
    }

    public Task EmitAsync(string channel, object payload, DateTimeOffset? timestampUtc = null)
    {
        return Task.CompletedTask;
    }

    public Task RaiseAttentionAsync(RimBridgeAttentionRequest attention)
    {
        return Task.CompletedTask;
    }

    public Task ClearAttentionAsync(string attentionId = null)
    {
        return Task.CompletedTask;
    }
}
