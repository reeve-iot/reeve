using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol.Session;
using Reeve.Cluster;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed partial class MatterBridgeCommandHandler(
    MatterBridgeOptions options,
    IPluginHostServices hostServices,
    Action ensureOwner,
    MatterBridgeLinkSender sender,
    CancellationTokenSource linkStop,
    ILogger logger)
{
    private const int MaxDedupEntries = 4096;
    private readonly Lock dedupLock = new();
    private readonly Dictionary<string, MatterBridgeCommandResponse?> commandResponseCache = new(StringComparer.Ordinal);
    private readonly Queue<string> commandDedupOrder = new();

    private IDeviceControlAccess DeviceControl =>
        hostServices.TryGet<IDeviceControlAccess>()
            ?? throw new InvalidOperationException("Matter bridge requires the 'devices.control' capability.");

    internal async Task OnCanonicalCommandFrameAsync(SessionEnvelope envelope)
    {
        if (MatterBridgeSessionFrames.TryReadCanonicalCommand(envelope) is { IsSuccess: true, Payload: { } command })
        {
            await HandleCanonicalCommandAsync(command).ConfigureAwait(false);
        }
    }

    private async Task HandleCanonicalCommandAsync(MatterBridgeCanonicalCommand command)
    {
        var claim = TryClaimCorrelation(command.CorrelationId);
        if (!claim.Claimed)
        {
            await ReplayDuplicateAsync(command.CorrelationId, claim.CachedResponse).ConfigureAwait(false);
            return;
        }

        MatterBridgeCommandResponse? response;
        try
        {
            response = await ExecuteAsync(command).ConfigureAwait(false);
        }
        catch (Exception)
        {
            ReleaseClaim(command.CorrelationId);
            throw;
        }

        if (response is null) return;

        RememberResponse(command.CorrelationId, response);

        await SendCommandResponseAsync(response, linkStop.Token).ConfigureAwait(false);
    }

    private async Task ReplayDuplicateAsync(string correlationId, MatterBridgeCommandResponse? cachedResponse)
    {
        if (cachedResponse is { } prior)
        {
            LogDuplicateCommandCached(logger, correlationId);
            await SendCommandResponseAsync(prior, linkStop.Token).ConfigureAwait(false);
        }
        else
        {
            LogDuplicateCommandInFlight(logger, correlationId);
        }
    }

    private async Task<MatterBridgeCommandResponse?> ExecuteAsync(MatterBridgeCanonicalCommand command)
    {
        var sw = Stopwatch.StartNew();
        if (!Guid.TryParse(command.LogicalDeviceId, out var deviceId))
        {
            return MatterBridgeProjection.ToErrorResponse(
                command.CorrelationId, MatterBridgeProjection.NotVisibleReason, $"Invalid logicalDeviceId '{command.LogicalDeviceId}'.", sw.Elapsed.TotalMilliseconds);
        }

        try
        {
            ensureOwner();
        }
        catch (OwnershipLostException)
        {
            LogCommandDroppedLinkLost(logger, command.CorrelationId);
            return null;
        }

        try
        {
            var result = await DeviceControl
                .SendCanonicalCommandForUserAsync(options.BridgeIdentityId!.Value, deviceId, command.Request, linkStop.Token)
                .ConfigureAwait(false);
            return MatterBridgeProjection.ToCommandResponse(command.CorrelationId, result, sw.Elapsed.TotalMilliseconds);
        }
        catch (PluginPermissionDeniedException ex)
        {
            return MatterBridgeProjection.ToErrorResponse(
                command.CorrelationId, "NotControllable", ex.Message, sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            return MatterBridgeProjection.ToErrorResponse(
                command.CorrelationId, "Rejected", ex.Message, sw.Elapsed.TotalMilliseconds);
        }
    }

    private Task<bool> SendCommandResponseAsync(MatterBridgeCommandResponse response, CancellationToken ct) =>
        sender.SendCommandAsync(
            MatterBridgeCommandKinds.CommandResponse,
            MatterBridgeSessionFrames.CreateCommandResponseCommand(response, Guid.NewGuid()),
            response, ct);

    private (bool Claimed, MatterBridgeCommandResponse? CachedResponse) TryClaimCorrelation(string correlationId)
    {
        lock (dedupLock)
        {
            if (commandResponseCache.TryGetValue(correlationId, out var existing))
            {
                return (false, existing);
            }
            while (commandResponseCache.Count >= MaxDedupEntries && commandDedupOrder.Count > 0)
            {
                var oldest = commandDedupOrder.Dequeue();
                if (commandResponseCache.Remove(oldest))
                {
                    break;
                }
            }
            commandResponseCache[correlationId] = null;
            commandDedupOrder.Enqueue(correlationId);
            return (true, null);
        }
    }

    private void RememberResponse(string correlationId, MatterBridgeCommandResponse response)
    {
        lock (dedupLock)
        {
            if (!commandResponseCache.ContainsKey(correlationId))
            {
                commandDedupOrder.Enqueue(correlationId);
            }
            commandResponseCache[correlationId] = response;
        }
    }

    private void ReleaseClaim(string correlationId)
    {
        lock (dedupLock)
        {
            if (commandResponseCache.TryGetValue(correlationId, out var v) && v is null)
            {
                commandResponseCache.Remove(correlationId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Matter bridge dropped a duplicate canonical command (correlationId {CorrelationId}); re-emitting the cached response.")]
    private static partial void LogDuplicateCommandCached(ILogger logger, string correlationId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Matter bridge dropped an in-flight duplicate canonical command (correlationId {CorrelationId}); the first apply is still running.")]
    private static partial void LogDuplicateCommandInFlight(ILogger logger, string correlationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Matter bridge dropped canonical command {CorrelationId}: this replica no longer holds the link.")]
    private static partial void LogCommandDroppedLinkLost(ILogger logger, string correlationId);
}
