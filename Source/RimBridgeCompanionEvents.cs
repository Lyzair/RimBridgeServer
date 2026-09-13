using System;
using System.Threading.Tasks;
using Lib.GAB.Attention;
using Lib.GAB.Events;
using RimBridgeServer.Sdk;

namespace RimBridgeServer;

internal sealed class RimBridgeCompanionEvents : IRimBridgeEvents
{
    private readonly IEventManager _eventManager;
    private readonly IAttentionManager _attentionManager;

    public RimBridgeCompanionEvents(IEventManager eventManager, IAttentionManager attentionManager)
    {
        _eventManager = eventManager ?? throw new ArgumentNullException(nameof(eventManager));
        _attentionManager = attentionManager;
    }

    public bool IsReady => true;

    public bool AttentionEnabled => _attentionManager?.IsEnabled == true;

    public void RegisterChannel(string channel, string description = null)
    {
        if (string.IsNullOrWhiteSpace(channel))
            return;

        try
        {
            _eventManager.RegisterChannel(channel, description);
        }
        catch
        {
        }
    }

    public int SubscriberCount(string channel)
    {
        if (string.IsNullOrWhiteSpace(channel))
            return 0;

        try
        {
            return _eventManager.GetSubscriberCount(channel);
        }
        catch
        {
            return 0;
        }
    }

    public async Task EmitAsync(string channel, object payload, DateTimeOffset? timestampUtc = null)
    {
        if (string.IsNullOrWhiteSpace(channel) || payload == null)
            return;

        try
        {
            await _eventManager.EmitEventAsync(channel, payload, timestampUtc);
        }
        catch
        {
        }
    }

    public async Task RaiseAttentionAsync(RimBridgeAttentionRequest attention)
    {
        if (attention == null || AttentionEnabled == false)
            return;

        try
        {
            await _attentionManager.PublishAsync(new AttentionItem
            {
                AttentionId = string.IsNullOrWhiteSpace(attention.AttentionId)
                    ? Guid.NewGuid().ToString("N")
                    : attention.AttentionId,
                State = "open",
                Severity = string.IsNullOrWhiteSpace(attention.Severity) ? "warning" : attention.Severity,
                Blocking = attention.Blocking,
                StateInvalidated = attention.StateInvalidated,
                Summary = attention.Summary ?? string.Empty
            });
        }
        catch
        {
        }
    }

    public async Task ClearAttentionAsync(string attentionId = null)
    {
        if (AttentionEnabled == false)
            return;

        try
        {
            var current = _attentionManager.GetCurrent();
            if (current == null)
                return;

            if (!string.IsNullOrWhiteSpace(attentionId)
                && !string.Equals(current.AttentionId, attentionId, StringComparison.Ordinal))
                return;

            await _attentionManager.ClearAsync(current);
        }
        catch
        {
        }
    }
}
