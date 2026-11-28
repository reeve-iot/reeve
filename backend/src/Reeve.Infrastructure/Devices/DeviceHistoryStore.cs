using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices;

public interface IDeviceHistoryStore
{
    Task<IReadOnlyList<Guid>> FindOrphansAsync(CancellationToken cancellationToken);

    Task<long> DeleteHistoryAsync(Guid logicalDeviceId, CancellationToken cancellationToken);
}

internal sealed class DeviceHistoryStore(ReeveDbContext dbContext) : IDeviceHistoryStore
{
    private const int BatchesPerTable = 100;

    public Task<IReadOnlyList<Guid>> FindOrphansAsync(CancellationToken cancellationToken) =>
        LogicalDeviceRemoval.FindOrphansAsync(dbContext, cancellationToken);

    public async Task<long> DeleteHistoryAsync(Guid logicalDeviceId, CancellationToken cancellationToken)
    {
        var deleted = await LogicalDeviceRemoval.DeleteHistoryAsync(dbContext, logicalDeviceId, cancellationToken, BatchesPerTable);
        deleted += await LogicalDeviceRemoval.DeleteAggregateRowsAsync(dbContext, logicalDeviceId, cancellationToken, BatchesPerTable);
        return deleted;
    }
}
