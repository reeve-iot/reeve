using Reeve.Contracts;

namespace Reeve.Application.Locations;

public interface ILocationService
{
    Task UpdateLocationAsync(Guid userId, Guid? accessTokenId, UpdateUserLocationRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<UserLocationResponse>> GetUserLocationsAsync(Guid userId, DateTimeOffset? from = null, DateTimeOffset? to = null, int limit = 100, DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default);
    Task<UserLocationResponse?> GetLatestUserLocationAsync(Guid userId, DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<UserLocationResponse>> GetLatestUserLocationsAsync(DeviceKind? deviceKind = null, string? reporterLabel = null, Guid? userId = null, CancellationToken cancellationToken = default);
}
