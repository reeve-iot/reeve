using Reeve.Mobile.Core.Models;

namespace Reeve.Mobile.Core.Abstractions;

public interface IOfflineCacheStore
{
    Task<DashboardSnapshot?> LoadDashboardAsync(CancellationToken cancellationToken = default);

    Task SaveDashboardAsync(DashboardSnapshot snapshot, CancellationToken cancellationToken = default);

    Task<FavouritesCopy?> LoadFavouritesAsync(CancellationToken cancellationToken = default);

    Task SaveFavouritesAsync(FavouritesCopy copy, CancellationToken cancellationToken = default);

    Task<DeviceSnapshot?> LoadDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default);

    Task SaveDeviceAsync(DeviceSnapshot snapshot, CancellationToken cancellationToken = default);

    Task PruneDeviceCacheAsync(IReadOnlyCollection<Guid> keepDeviceIds, CancellationToken cancellationToken = default);

    Task ClearAllAsync(CancellationToken cancellationToken = default);
}
