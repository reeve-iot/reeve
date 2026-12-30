using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Helpers;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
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
    HelperGraphs graphs,
    IHelperEvaluationRequests helpers,
    HelperMetrics metrics,
    ISystemClock clock,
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
            await Task.WhenAll(devices.Select(device => AnnounceAsync(notifier, device, publishState)));
        }
        catch (Exception exception)
        {
            LogNotAnnounced(logger, exception, logicalDeviceIds.Count);
        }
    }

    private async Task AnnounceAsync(ILogicalDeviceRealtimeNotifier notifier, LogicalDevice device, bool publishState)
    {
        await AttemptAsync(device.Id, () => notifier.NotifyActiveSourceChangedAsync(
            new LogicalDeviceActiveSourceChangedEvent(device.Id, device.ActiveSourceId), CancellationToken.None));
        if (device.ActiveSourceId is null)
        {
            return;
        }

        if (publishState)
        {
            await AttemptAsync(device.Id, () => PublishAsync(device));
        }

        await RequestHelpersAsync(device.Id);
    }

    private async Task PublishAsync(LogicalDevice device)
    {
        var reading = await liveStates.ShowLiveAsync(device, CancellationToken.None);
        if (CanonicalLiveStateProjection.From(device) is not { } projection)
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

    private async Task RequestHelpersAsync(Guid logicalDeviceId)
    {
        if (graphs.TryGet() is not { } graph)
        {
            return;
        }

        await Task.WhenAll(graph.DependentsOfDevice(logicalDeviceId).Select(helperId =>
        {
            metrics.RecordEvaluationTriggered(HelperTriggerSource.Device);
            return helpers.RequestAfterSwitchAsync(helperId, logicalDeviceId);
        }));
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "The active source changed on {DeviceCount} devices, but nothing was told about it. Helpers and waiting runs see the new source at its next report.")]
    private static partial void LogNotAnnounced(ILogger logger, Exception exception, int deviceCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The active source of logical device {LogicalDeviceId} changed, but not everything was told about it. What was missed sees the new source at its next report.")]
    private static partial void LogPartlyAnnounced(ILogger logger, Exception exception, Guid logicalDeviceId);
}
