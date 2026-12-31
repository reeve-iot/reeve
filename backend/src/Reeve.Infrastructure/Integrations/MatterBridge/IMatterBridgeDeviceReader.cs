using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

internal interface IMatterBridgeDeviceReader
{
    event Action<DeviceIngestViewInvalidation> Outdated;

    Task<IReadOnlyDictionary<Guid, MatterBridgeDeviceContent>> ReadVisibleAsync(
        Guid userId, IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken ct);
}

internal sealed record MatterBridgeDeviceContent(
    string Availability,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? CanonicalState,
    CapabilityAvailabilityDescriptor? Descriptor,
    IReadOnlyList<CanonicalUnmappedProperty>? UnmappedProperties = null,
    bool Silent = false);

internal sealed class MatterBridgeDeviceReader(
    IServiceScopeFactory scopeFactory, DeviceIngestViewCache views, ILiveDeviceStates liveStates, ISystemClock clock,
    IOptions<AutomationFreshnessOptions> freshness)
    : IMatterBridgeDeviceReader
{
    public event Action<DeviceIngestViewInvalidation> Outdated
    {
        add => views.Invalidated += value;
        remove => views.Invalidated -= value;
    }

    public async Task<IReadOnlyDictionary<Guid, MatterBridgeDeviceContent>> ReadVisibleAsync(
        Guid userId, IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken ct)
    {
        var visible = await VisibleAsync(userId, logicalDeviceIds, ct).ConfigureAwait(false);
        if (visible.Length == 0) return new Dictionary<Guid, MatterBridgeDeviceContent>();
        var devices = await views.GetAsync(visible, ct).ConfigureAwait(false);
        var readings = await liveStates.ReadAsync(
            [.. devices.Values.Select(device => new AskedDevice(device.Id, [.. device.Sources.Select(source => source.Id)]))],
            ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        return devices.ToDictionary(device => device.Key, device => ContentOf(device.Value, readings[device.Key].Sources, now));
    }

    private async Task<Guid[]> VisibleAsync(Guid userId, IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var access = await scope.ServiceProvider.GetRequiredService<DeviceAccessContextProvider>().GetAsync(userId, ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        return [.. logicalDeviceIds.Where(id => DeviceAccessContextProvider.ResolveAccess(access, id, now).CanView)];
    }

    private MatterBridgeDeviceContent ContentOf(DeviceIngestView device, HeldSourceState[] held, DateTimeOffset now)
    {
        var shown = device.ActiveSource ?? NewestHeardSourceWithDescriptor(device, held);
        var descriptor = shown is null ? null : device.OutboundDescriptorOf(shown.Id);
        var canonical = shown is null ? null : CanonicalOf(shown.Id, held);
        return new MatterBridgeDeviceContent(
            device.Availability.ToString(),
            device.ActiveSource is null ? null : DeviceProjection.BuildCanonicalState(canonical, descriptor),
            descriptor,
            canonical?.Device.UnmappedProperties,
            IsSilent(device, held, now));
    }

    private bool IsSilent(DeviceIngestView device, HeldSourceState[] held, DateTimeOffset now) =>
        DeviceFreshnessLabel.IsSilent(
            device.DeviceType,
            device.FreshnessTtlSecondsOverride,
            Array.Find(held, state => state.SourceId == device.ActiveSourceId)?.CapturedAtUtc,
            now,
            freshness.Value);

    private static CanonicalDeviceState? CanonicalOf(Guid sourceId, HeldSourceState[] held)
    {
        if (Array.Find(held, state => state.SourceId == sourceId)?.TypedStateJson is not { } json) return null;
        using var document = JsonDocument.Parse(json);
        return CanonicalDeviceStateReader.ReadTypedState(document);
    }

    private static DeviceIngestSource? NewestHeardSourceWithDescriptor(DeviceIngestView device, HeldSourceState[] held) =>
        device.Sources
            .Where(source => source.Descriptor is not null)
            .MaxBy(source => Array.Find(held, state => state.SourceId == source.Id)?.CapturedAtUtc ?? DateTimeOffset.MinValue);
}
