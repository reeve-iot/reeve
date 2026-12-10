using Microsoft.Extensions.Logging;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed partial class MatterBridgeButtonPressDelivery
{
    private readonly Func<bool> pressesOpen;
    private readonly bool clustered;
    private readonly Func<bool> isOwner;
    private readonly DomainMetrics metrics;
    private readonly MatterBridgeStateDelivery delivery;
    private readonly MatterBridgeLinkSender sender;
    private readonly MatterBridgeLinkSequence sequence;
    private readonly Lazy<MatterBridgeButtonPressDedup?> pressDedup;
    private readonly ILogger logger;

    internal MatterBridgeButtonPressDelivery(
        Func<bool> pressesOpen,
        bool clustered,
        Func<bool> isOwner,
        Func<TimeProvider> time,
        DomainMetrics metrics,
        MatterBridgeStateDelivery delivery,
        MatterBridgeLinkSender sender,
        MatterBridgeLinkSequence sequence,
        ILogger logger)
    {
        this.pressesOpen = pressesOpen;
        this.clustered = clustered;
        this.isOwner = isOwner;
        this.metrics = metrics;
        this.delivery = delivery;
        this.sender = sender;
        this.sequence = sequence;
        this.logger = logger;
        pressDedup = new Lazy<MatterBridgeButtonPressDedup?>(() => clustered ? new MatterBridgeButtonPressDedup(time()) : null);
    }

    internal Task HandleDeviceEventAsync(DeviceEventSnapshot snapshot, CancellationToken ct)
    {
        if (!pressesOpen() || snapshot.Payload.ButtonIndex is not int buttonIndex) return Task.CompletedTask;
        return DeliverPressAsync(snapshot.LogicalDeviceId, buttonIndex, snapshot.OccurredAtUtc,
            () => FireDedupKey.ForEventFire(snapshot), Guid.Empty, ct);
    }

    internal Task OnForwardedPressAsync(MatterBridgeButtonPress press, CancellationToken ct) =>
        pressesOpen()
            ? DeliverPressAsync(press.LogicalDeviceId, press.ButtonIndex, press.OccurredAtUtc, () => press.DedupKey, press.OriginProcessId, ct)
            : Task.CompletedTask;

    private async Task DeliverPressAsync(
        Guid deviceId, int buttonIndex, DateTimeOffset occurredAtUtc, Func<string> dedupKey, Guid origin, CancellationToken ct)
    {
        if (!delivery.ExposedVisibleDevices.TryGetValue(deviceId, out var type) || type != DeviceType.SceneController) return;

        if (clustered && !isOwner()) return;

        if (pressDedup.Value is { } dedup && !dedup.Admit(dedupKey(), origin))
        {
            metrics.RecordMatterBridgeButtonPress("deduplicated");
            LogDuplicateButtonPress(logger, deviceId);
            return;
        }

        var sendGate = delivery.SendGateFor(deviceId);
        try
        {
            await sendGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var message = new MatterBridgeStateMessage(
                    LogicalDeviceId: deviceId.ToString(),
                    CanonicalState: new Dictionary<string, CanonicalCapabilityStateValue?>
                    {
                        ["scenecontroller.button"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: buttonIndex),
                    },
                    Timestamp: occurredAtUtc.ToString("O"),
                    SequenceNumber: sequence.Next(),
                    Availability: null);

                var sent = await sender.SendCommandAsync(MatterBridgeCommandKinds.State, MatterBridgeSessionFrames.CreateStateCommand(message), message, ct)
                    .ConfigureAwait(false);
                metrics.RecordMatterBridgeButtonPress(sent ? "delivered" : "send_failed");
            }
            finally { sendGate.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            metrics.RecordMatterBridgeButtonPress("send_failed");
            logger.LogWarning(ex, "Matter bridge failed to forward a button event for device {DeviceId}.", deviceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Matter bridge dropped a duplicate copy of a button press for device {DeviceId}.")]
    private static partial void LogDuplicateButtonPress(ILogger logger, Guid deviceId);
}
