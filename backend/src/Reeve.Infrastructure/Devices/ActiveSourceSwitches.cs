using System.Collections.Concurrent;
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
            var devices = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().LogicalDevices.AsNoTracking()
                .Include(device => device.Sources).ThenInclude(source => source.CurrentState)
                .AsSplitQuery()
                .Where(device => logicalDeviceIds.Contains(device.Id))
                .ToListAsync();
            var shown = publishState ? await ShowAsync(devices) : [];
            var clients = TellClientsAsync(scope.ServiceProvider, devices, shown);
            var automations = Task.WhenAll(devices
                .Where(device => device.ActiveSourceId is not null)
                .Select(device => TellAutomationsAsync(device, shown.GetValueOrDefault(device.Id))));
            await Task.WhenAll(clients, automations);
        }
        catch (Exception exception)
        {
            LogNotAnnounced(logger, exception, logicalDeviceIds.Count);
        }
    }

    private async Task<Dictionary<Guid, ShownSource>> ShowAsync(IReadOnlyCollection<LogicalDevice> devices)
    {
        var shown = new ConcurrentDictionary<Guid, ShownSource>();
        await Task.WhenAll(devices
            .Where(device => device.ActiveSourceId is not null)
            .Select(device => AttemptAsync(device.Id, async () =>
            {
                var reading = await liveStates.ShowLiveAsync(device, CancellationToken.None);
                shown[device.Id] = new ShownSource(reading, CanonicalLiveStateProjection.From(device));
            })));
        return new Dictionary<Guid, ShownSource>(shown);
    }

    private async Task TellClientsAsync(
        IServiceProvider services, IReadOnlyCollection<LogicalDevice> devices, IReadOnlyDictionary<Guid, ShownSource> shown)
    {
        try
        {
            await definitions.AnnounceAsync([.. devices.Select(device => device.Id)]);
            var switches = services.GetRequiredService<ILogicalDeviceRealtimeNotifier>();
            await Task.WhenAll(devices.Select(device => AttemptAsync(device.Id, () => switches.NotifyActiveSourceChangedAsync(
                new LogicalDeviceActiveSourceChangedEvent(device.Id, device.ActiveSourceId), CancellationToken.None))));
            if (shown.Count == 0)
            {
                return;
            }

            var lostInstances = await services.GetRequiredService<SessionLossReader>().ReadLostAsync(
                devices.Select(device => device.PluginInstanceId).OfType<Guid>(), CancellationToken.None);
            var values = services.GetRequiredService<IDeviceRealtimeNotifier>();
            var current = await NotOvertakenAsync([.. devices.Where(device => shown.ContainsKey(device.Id))]);
            await Task.WhenAll(current
                .Select(device => AttemptAsync(device.Id, () => values.NotifyDeviceStateChangedAsync(
                    ValuesOf(device, shown[device.Id].Projection?.State, lostInstances), CancellationToken.None))));
        }
        catch (Exception exception)
        {
            LogClientsNotTold(logger, exception, devices.Count);
        }
    }

    private async Task<IEnumerable<LogicalDevice>> NotOvertakenAsync(IReadOnlyCollection<LogicalDevice> devices)
    {
        var readings = await liveStates.ReadAsync([.. devices.Select(device => device.AsAsked())], CancellationToken.None);
        return devices.Where(device => !readings[device.Id].Sources.Any(source =>
            source.SourceId == device.ActiveSourceId && source.StateVersion > (device.CurrentState?.StateVersion ?? 0)));
    }

    private async Task TellAutomationsAsync(LogicalDevice device, ShownSource? shown)
    {
        if (shown?.Projection is { } projection)
        {
            await AttemptAsync(device.Id, () => FeedAsync(device, projection, shown.Reading));
        }

        await RequestHelpersAsync(device);
    }

    private Task FeedAsync(LogicalDevice device, CanonicalLiveStateProjection projection, DeviceReading reading)
    {
        var snapshot = TypedDeviceSnapshots.Build(
            device.Id, device.SourceId, device.DeviceType, device.Availability, projection.CanonicalState, clock.UtcNow,
            DeviceProjection.DeserializeAvailabilityDescriptor(device.CurrentState?.CapabilityDescriptorJson));
        return typedFeed.PublishAsync(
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
            device.UpdatedAtUtc,
            lastSeen ?? now,
            DeviceFreshnessLabel.Compute(
                device.Availability, lastSeen, now,
                DeviceFreshnessLabel.ResolveTtl(device.DeviceType, freshness.Value, device.FreshnessTtlSecondsOverride), sessionLost),
            device.DeviceType,
            canonicalState)
        {
            DeviceSourceId = device.ActiveSourceId,
            Silent = DeviceFreshnessLabel.IsSilent(device.DeviceType, device.FreshnessTtlSecondsOverride, lastSeen, now, freshness.Value),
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

    private sealed record ShownSource(DeviceReading Reading, CanonicalLiveStateProjection? Projection);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The active source changed on {DeviceCount} devices, but nothing was told about it. Helpers and waiting runs see the new source at its next report.")]
    private static partial void LogNotAnnounced(ILogger logger, Exception exception, int deviceCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The active source changed on {DeviceCount} devices, but the clients were not told all of it. They see it at their next read of the device.")]
    private static partial void LogClientsNotTold(ILogger logger, Exception exception, int deviceCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The active source of logical device {LogicalDeviceId} changed, but not everything was told about it. What was missed sees the new source at its next report.")]
    private static partial void LogPartlyAnnounced(ILogger logger, Exception exception, Guid logicalDeviceId);
}
