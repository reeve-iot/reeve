using Reeve.Contracts;

namespace Reeve.Application.Geofences;

public interface IGeofenceService
{
    Task<IReadOnlyCollection<GeofenceResponse>> GetGeofencesAsync(CancellationToken cancellationToken = default);
    Task<GeofenceResponse?> GetGeofenceAsync(Guid id, CancellationToken cancellationToken = default);
    Task<GeofenceResponse> CreateGeofenceAsync(Guid creatorUserId, CreateGeofenceRequest request, CancellationToken cancellationToken = default);
    Task UpdateGeofenceAsync(Guid id, UpdateGeofenceRequest request, CancellationToken cancellationToken = default);
    Task DeleteGeofenceAsync(Guid id, CancellationToken cancellationToken = default);
}
