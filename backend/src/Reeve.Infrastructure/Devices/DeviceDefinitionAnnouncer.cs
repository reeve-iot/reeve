using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices;

public interface IDeviceDefinitionAnnouncer
{
    Task AnnounceAsync(IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken cancellationToken = default);
}

public sealed partial class DeviceDefinitionAnnouncer(
    IServiceScopeFactory scopes,
    ILogger<DeviceDefinitionAnnouncer> logger) : IDeviceDefinitionAnnouncer
{
    public async Task AnnounceAsync(IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken cancellationToken = default)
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
                .Include(device => device.ChannelLabels)
                .AsSplitQuery()
                .Where(device => logicalDeviceIds.Contains(device.Id))
                .ToListAsync(cancellationToken);
            var notifier = scope.ServiceProvider.GetRequiredService<IDeviceRealtimeNotifier>();
            foreach (var device in devices)
            {
                await notifier.NotifyDeviceDefinitionChangedAsync(DefinitionOf(device), cancellationToken);
            }
        }
        catch (Exception exception)
        {
            LogNotAnnounced(logger, exception, logicalDeviceIds.Count);
        }
    }

    private static DeviceDefinitionChangedEvent DefinitionOf(LogicalDevice device) =>
        new(
            device.Id,
            device.DeviceType,
            DeviceDescriptors.Of(device),
            [.. device.Sources
                .OrderBy(source => source.Priority)
                .Select(source => new DeviceSourceDefinition(source.Id, source.DeviceType, DeviceDescriptors.Of(source)))]);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The changed definition of {DeviceCount} devices was not sent to the clients. They see it at their next read of the device.")]
    private static partial void LogNotAnnounced(ILogger logger, Exception exception, int deviceCount);
}
