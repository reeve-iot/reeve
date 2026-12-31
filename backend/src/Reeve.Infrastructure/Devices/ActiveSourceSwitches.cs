using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Devices;

public interface IActiveSourceSwitches
{
    Task AnnounceAsync(IReadOnlyCollection<Guid> logicalDeviceIds);

    Task AnnounceWithoutStateAsync(Guid logicalDeviceId);
}

public sealed partial class ActiveSourceSwitches(
    IServiceScopeFactory scopes,
    ILiveDeviceStates liveStates,
    InfrastructureTypedDeviceStateFeed typedFeed,
    IDeviceDefinitionAnnouncer definitions,
    HelperGraphs graphs,
    IHelperEvaluationRequests helpers,
    HelperMetrics metrics,
    ISystemClock clock,
    IOptions<AutomationFreshnessOptions> freshness,
    IOptions<TelemetryIngestOptions> telemetryIngest,
    ILogger<ActiveSourceSwitches> logger) : IActiveSourceSwitches
{
    public Task AnnounceAsync(IReadOnlyCollection<Guid> logicalDeviceIds) =>
        AnnounceAsync(logicalDeviceIds, publishState: true);

    public Task AnnounceWithoutStateAsync(Guid logicalDeviceId) =>
        AnnounceAsync([logicalDeviceId], publishState: false);

    private async Task AnnounceAsync(IReadOnlyCollection<Guid> logicalDeviceIds, bool publishState)
    {
        if (logicalDeviceIds.Count == 0)
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var notifier = scope.ServiceProvider.GetRequiredService<ILogicalDeviceRealtimeNotifier>();
            var devices = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().LogicalDevices.AsNoTracking()
                .Include(device => device.Sources).ThenInclude(source => source.CurrentState)
                .AsSplitQuery()
                .Where(device => logicalDeviceIds.Contains(device.Id))
                .ToListAsync();
            await definitions.AnnounceAsync(logicalDeviceIds);
            var values = publishState ? await ValueChannelAsync(scope.ServiceProvider, devices) : null;
            await Task.WhenAll(devices.Select(device => AnnounceAsync(notifier, device, values)));
        }
        catch (Exception exception)
        {
            LogNotAnnounced(logger, exception, logicalDeviceIds.Count);
        }
    }

    private static async Task<ValueChannel> ValueChannelAsync(IServiceProvider services, IReadOnlyCollection<LogicalDevice> devices) =>
        new(
            services.GetRequiredService<IDeviceRealtimeNotifier>(),
            await services.GetRequiredService<SessionLossReader>().ReadLostAsync(
                devices.Select(device => device.PluginInstanceId).OfType<Guid>(), CancellationToken.None));

    private async Task AnnounceAsync(ILogicalDeviceRealtimeNotifier notifier, LogicalDevice device, ValueChannel? values)
    {
        await AttemptAsync(device.Id, () => notifier.NotifyActiveSourceChangedAsync(
            new LogicalDeviceActiveSourceChangedEvent(device.Id, device.ActiveSourceId), CancellationToken.None));
        if (device.ActiveSourceId is null)
        {
            return;
        }

        if (values is not null)
        {
            await AttemptAsync(device.Id, () => PublishAsync(values, device));
        }

        await RequestHelpersAsync(device);
    }

    private async Task PublishAsync(ValueChannel values, LogicalDevice device)
    {
        var reading = await liveStates.ShowLiveAsync(device, CancellationToken.None);
        var projection = CanonicalLiveStateProjection.From(device);
        await AttemptAsync(device.Id, () => values.Notifier.NotifyDeviceStateChangedAsync(
            ValuesOf(device, projection?.State, values.LostInstances), CancellationToken.None));
        if (projection is null)
        {
            return;
        }

        var snapshot = TypedDeviceSnapshots.Build(
            device.Id, device.SourceId, device.DeviceType, device.Availability, projection.CanonicalState, clock.UtcNow,
            DeviceProjection.DeserializeAvailabilityDescriptor(device.CurrentState?.CapabilityDescriptorJson));
        await typedFeed.PublishAsync(
            snapshot, projection.State,
            new InfrastructureTypedDeviceStateFeed.CanonicalStateStamp(projection.SourceId, projection.Version, reading.WaitingRuns),
            CancellationToken.None);
    }

    private DeviceStateChangedEvent ValuesOf(
        LogicalDevice device,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? canonicalState,
        IReadOnlySet<Guid> lostInstances)
    {
        var now = clock.UtcNow;
        var lastSeen = device.CurrentState?.LastSeenAtUtc;
        var raw = device.CurrentState?.RawPayloadJson?.RootElement.Clone();
        var sessionLost = device.PluginInstanceId is { } instanceId && lostInstances.Contains(instanceId);
        return new DeviceStateChangedEvent(
            device.Id,
            raw,
            now,
            lastSeen ?? now,
            DeviceFreshnessLabel.Compute(
                device.Availability, lastSeen, now,
                DeviceFreshnessLabel.ResolveTtl(device.DeviceType, freshness.Value, device.FreshnessTtlSecondsOverride), sessionLost),
            device.DeviceType,
            canonicalState)
        {
            DeviceSourceId = device.ActiveSourceId,
            Silent = DeviceFreshnessLabel.IsSilent(device.DeviceType, lastSeen, now, freshness.Value),
            SourceCanonicalState = canonicalState,
            SourceState = raw,
        };
    }

    private async Task RequestHelpersAsync(LogicalDevice device)
    {
        if (graphs.TryGet()?.DependentsOfDevice(device.Id) is not { Count: > 0 } dependents)
        {
            return;
        }

        DateTimeOffset? lateReportAtUtc = null;
        await AttemptAsync(device.Id, async () => lateReportAtUtc = await LateReportAsync(device));
        await Task.WhenAll(dependents.Select(helperId =>
        {
            metrics.RecordEvaluationTriggered(HelperTriggerSource.Device);
            return helpers.RequestAfterSwitchAsync(helperId, device.Id, lateReportAtUtc);
        }));
    }

    private async Task<DateTimeOffset?> LateReportAsync(LogicalDevice device)
    {
        var reading = (await liveStates.ReadAsync([device.AsAsked()], CancellationToken.None))[device.Id];
        var valueAtUtc = reading.Sources.FirstOrDefault(source => source.SourceId == device.ActiveSourceId)?.ValueAtUtc;
        return StateFreshnessGate.IsStale(
            valueAtUtc, clock.UtcNow, clock, freshness.Value.StaleTtl, telemetryIngest.Value.SourceTimeWindow, out _)
            ? valueAtUtc
            : null;
    }

    private async Task AttemptAsync(Guid logicalDeviceId, Func<Task> announce)
    {
        try
        {
            await announce();
        }
        catch (Exception exception)
        {
            LogPartlyAnnounced(logger, exception, logicalDeviceId);
        }
    }

    private sealed record ValueChannel(IDeviceRealtimeNotifier Notifier, IReadOnlySet<Guid> LostInstances);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The active source changed on {DeviceCount} devices, but nothing was told about it. Helpers and waiting runs see the new source at its next report.")]
    private static partial void LogNotAnnounced(ILogger logger, Exception exception, int deviceCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The active source of logical device {LogicalDeviceId} changed, but not everything was told about it. What was missed sees the new source at its next report.")]
    private static partial void LogPartlyAnnounced(ILogger logger, Exception exception, Guid logicalDeviceId);
}
