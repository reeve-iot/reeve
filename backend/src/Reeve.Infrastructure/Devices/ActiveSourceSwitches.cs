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

    Task PublishStateAsync(Guid logicalDeviceId);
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
    public async Task AnnounceAsync(IReadOnlyCollection<Guid> logicalDeviceIds)
    {
        if (logicalDeviceIds.Count == 0)
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var notifier = scope.ServiceProvider.GetRequiredService<ILogicalDeviceRealtimeNotifier>();
            var devices = await LoadAsync(scope, logicalDeviceIds);
            await Task.WhenAll(devices.Select(device => AnnounceAsync(notifier, device)));
        }
        catch (Exception exception)
        {
            LogNotAnnounced(logger, exception, logicalDeviceIds.Count);
        }
    }

    public Task PublishStateAsync(Guid logicalDeviceId) =>
        AttemptAsync(logicalDeviceId, async () =>
        {
            await using var scope = scopes.CreateAsyncScope();
            foreach (var device in await LoadAsync(scope, [logicalDeviceId]))
            {
                await PublishAsync(device);
            }
        });

    private static Task<List<LogicalDevice>> LoadAsync(AsyncServiceScope scope, IReadOnlyCollection<Guid> logicalDeviceIds) =>
        scope.ServiceProvider.GetRequiredService<ReeveDbContext>().LogicalDevices.AsNoTracking()
            .Include(device => device.Sources).ThenInclude(source => source.CurrentState)
            .AsSplitQuery()
            .Where(device => logicalDeviceIds.Contains(device.Id))
            .ToListAsync();

    private async Task AnnounceAsync(ILogicalDeviceRealtimeNotifier notifier, LogicalDevice device)
    {
        if (device.ActiveSourceId is not { } activeSourceId)
        {
            return;
        }

        await AttemptAsync(device.Id, () => notifier.NotifyActiveSourceChangedAsync(
            new LogicalDeviceActiveSourceChangedEvent(device.Id, activeSourceId), CancellationToken.None));
        await AttemptAsync(device.Id, () => PublishAsync(device));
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Another source took over on {DeviceCount} devices, but nothing was told about it. Helpers and waiting runs see the new source at its next report.")]
    private static partial void LogNotAnnounced(ILogger logger, Exception exception, int deviceCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The state of logical device {LogicalDeviceId} was not passed on to everything that follows its active source. What was missed sees it at the next report.")]
    private static partial void LogPartlyAnnounced(ILogger logger, Exception exception, Guid logicalDeviceId);
}
