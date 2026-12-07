using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Contracts.Serialization;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Cluster;

public sealed partial class MatterBridgeInboundFrameRelay : IMatterBridgeInboundFrameRelay, IDisposable
{
    public sealed record MatterBridgeInboundFrameHint(SessionEnvelope Envelope);

    internal const int MaxForwardedFrameBytes = 64 * 1024;

    private readonly IClusterBus _clusterBus;
    private readonly ILogger<MatterBridgeInboundFrameRelay> _logger;

    [SingleNodeState("Local delegate table for this process's subscribers (the bridge host's forwarded-frame ingest hook). What crosses replicas is the frame on ClusterChannels.MatterBridgeInboundFrame, not the handler table.")]
    private readonly ConcurrentDictionary<Guid, Func<SessionEnvelope, CancellationToken, Task>> _subscribers = new();
    private readonly IDisposable? _busSubscription;

    public MatterBridgeInboundFrameRelay(
        IClusterBus clusterBus,
        ILogger<MatterBridgeInboundFrameRelay> logger)
    {
        _clusterBus = clusterBus;
        _logger = logger;

        _busSubscription = _clusterBus.Subscribe<MatterBridgeInboundFrameHint>(
            ClusterChannels.MatterBridgeInboundFrame,
            (hint, ct) => DispatchLocalAsync(hint.Envelope, ct));
    }

    public async ValueTask<bool> TryForwardAsync(SessionEnvelope envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        int byteCount;
        try
        {
            byteCount = System.Text.Encoding.UTF8.GetByteCount(
                JsonSerializer.Serialize(envelope, JsonSerializerOptionsDefaults.CanonicalWire));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Matter bridge could not serialize an inbound {DataKind} DATA frame (messageId {MessageId}) for forwarding to the link owner; dropping it.",
                envelope.DataKind, envelope.MessageId);
            return false;
        }

        if (byteCount > MaxForwardedFrameBytes)
        {
            _logger.LogWarning(
                "Matter bridge refused to forward an oversized inbound {DataKind} DATA frame (messageId {MessageId}): {Bytes} bytes exceeds the {Cap}-byte cross-replica cap. Dropping it rather than publishing an unbounded payload onto the cluster bus.",
                envelope.DataKind, envelope.MessageId, byteCount, MaxForwardedFrameBytes);
            return false;
        }

        try
        {
            var receivers = await _clusterBus
                .PublishCountedAsync(ClusterChannels.MatterBridgeInboundFrame, new MatterBridgeInboundFrameHint(envelope), cancellationToken)
                .ConfigureAwait(false);
            return receivers > 0;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Matter bridge failed to forward an inbound {DataKind} DATA frame (messageId {MessageId}) to the link owner.",
                envelope.DataKind, envelope.MessageId);
            return false;
        }
    }

    public IDisposable Subscribe(Func<SessionEnvelope, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var key = Guid.NewGuid();
        _subscribers[key] = handler;
        return new Subscription(this, key);
    }

    private async Task DispatchLocalAsync(SessionEnvelope envelope, CancellationToken ct)
    {
        if (_subscribers.IsEmpty)
        {
            LogFrameWithoutSubscriber(_logger, envelope.DataKind);
            return;
        }

        foreach (var handler in _subscribers.Values)
        {
            try
            {
                await handler(envelope, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "A forwarded Matter-bridge {DataKind} DATA frame subscriber threw.", envelope.DataKind);
            }
        }
    }

    public void Dispose() => _busSubscription?.Dispose();

    private sealed class Subscription(MatterBridgeInboundFrameRelay owner, Guid key) : IDisposable
    {
        public void Dispose() => owner._subscribers.TryRemove(key, out _);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Received a forwarded Matter-bridge {DataKind} DATA frame with no local subscriber; ignoring.")]
    private static partial void LogFrameWithoutSubscriber(ILogger logger, string? dataKind);
}
