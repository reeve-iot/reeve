using System.Text.Json;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Devices;

internal sealed record SpokenState(
    Guid SourceId,
    JsonElement? Raw,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? Values,
    DateTimeOffset CapturedAtUtc,
    DateTimeOffset? LastSeenAtUtc,
    DateTimeOffset? LastReportAtUtc);

internal abstract record DeviceStateMessage
{
    private DeviceStateMessage()
    {
    }

    public static DeviceStateMessage Of(
        DeviceFacts device, SpokenState spoken, DateTimeOffset now, AutomationFreshnessOptions options, bool sessionLost = false)
    {
        var lastSeen = spoken.LastSeenAtUtc;
        var source = device.SourceOf(spoken.SourceId);
        var speaksForDevice = device.ActiveSourceId == spoken.SourceId;
        var windowType = speaksForDevice ? device.DeviceType : source?.DeviceType ?? device.DeviceType;
        var label = DeviceFreshnessLabel.Compute(
            ActiveSourceSelection.AvailabilityOf(source?.Health),
            lastSeen,
            now,
            DeviceFreshnessLabel.ResolveTtl(windowType, options, device.FreshnessTtlSecondsOverride),
            sessionLost);
        if (!speaksForDevice)
        {
            return new OfSource(new DeviceSourceStateChangedEvent(
                device.Id, spoken.SourceId, spoken.Raw, spoken.CapturedAtUtc, lastSeen ?? now, label, spoken.Values));
        }

        return new OfDevice(new DeviceStateChangedEvent(
            device.Id, spoken.Raw, spoken.CapturedAtUtc, lastSeen ?? now, label, device.DeviceType, spoken.Values)
        {
            DeviceSourceId = spoken.SourceId,
            Silent = DeviceFreshnessLabel.IsSilent(device.DeviceType, device.FreshnessTtlSecondsOverride, spoken.LastReportAtUtc, now, options),
            SourceCanonicalState = spoken.Values,
            SourceState = spoken.Raw,
        });
    }

    public abstract Task SendAsync(IDeviceRealtimeNotifier notifier, CancellationToken cancellationToken);

    public sealed record OfDevice(DeviceStateChangedEvent Event) : DeviceStateMessage
    {
        public override Task SendAsync(IDeviceRealtimeNotifier notifier, CancellationToken cancellationToken) =>
            notifier.NotifyDeviceStateChangedAsync(Event, cancellationToken);
    }

    public sealed record OfSource(DeviceSourceStateChangedEvent Event) : DeviceStateMessage
    {
        public override Task SendAsync(IDeviceRealtimeNotifier notifier, CancellationToken cancellationToken) =>
            notifier.NotifyDeviceSourceStateChangedAsync(Event, cancellationToken);
    }
}
