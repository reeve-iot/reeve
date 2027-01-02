namespace Reeve.Infrastructure.Administration;

internal sealed record UserRemoved(Guid UserId, IReadOnlyList<Guid> GeofenceIds);
