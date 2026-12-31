using System.Text.Json.Nodes;

namespace Reeve.Contracts;

public sealed record UserPreferencesResponse(
    IReadOnlyCollection<Guid> FavoriteDeviceIds,
    IReadOnlyDictionary<string, object?> CustomProperties);

public sealed record UpdateUserPreferencesRequest(
    IReadOnlyCollection<Guid>? FavoriteDeviceIds = null,
    IReadOnlyDictionary<string, object?>? CustomProperties = null);
