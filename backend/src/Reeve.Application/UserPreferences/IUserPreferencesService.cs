using Reeve.Contracts;

namespace Reeve.Application.UserPreferences;

public interface IUserPreferencesService
{
    Task<UserPreferencesResponse> GetAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<UserPreferencesResponse> UpdateAsync(Guid userId, UpdateUserPreferencesRequest request, CancellationToken cancellationToken = default);
    Task<UserPreferencesResponse> AddFavoriteAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken = default);
    Task<UserPreferencesResponse> RemoveFavoriteAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken = default);
}
