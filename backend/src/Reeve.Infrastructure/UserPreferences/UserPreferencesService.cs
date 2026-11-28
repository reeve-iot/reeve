using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Authorization;
using Reeve.Application.UserPreferences;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.UserPreferences;

public sealed class UserPreferencesService(
    ReeveDbContext dbContext,
    IAuthorizationService authorizationService) : IUserPreferencesService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal const int MaxCustomPropertiesBytes = 64 * 1024;

    public async Task<UserPreferencesResponse> GetAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var preferences = await dbContext.UserPreferences
            .AsNoTracking()
            .SingleOrDefaultAsync(entity => entity.UserId == userId, cancellationToken);

        if (preferences is null)
        {
            return new UserPreferencesResponse([], new Dictionary<string, object?>());
        }

        var validatedFavoriteDeviceIds = await ResolveAccessibleFavoriteDeviceIdsAsync(
            userId,
            preferences.FavoriteDeviceIds,
            cancellationToken);

        var customProperties = DeserializeCustomProperties(preferences.CustomProperties);

        return new UserPreferencesResponse(validatedFavoriteDeviceIds, customProperties);
    }

    public async Task<UserPreferencesResponse> UpdateAsync(Guid userId, UpdateUserPreferencesRequest request, CancellationToken cancellationToken = default)
    {
        if (!await dbContext.Users.AnyAsync(entity => entity.Id == userId, cancellationToken))
        {
            throw new InvalidOperationException($"User '{userId}' not found.");
        }

        var preferences = await dbContext.UserPreferences
            .SingleOrDefaultAsync(entity => entity.UserId == userId, cancellationToken);

        if (preferences is null)
        {
            var initialFavorites = request.FavoriteDeviceIds is not null
                ? await ResolveAccessibleFavoriteDeviceIdsAsync(userId, request.FavoriteDeviceIds, cancellationToken)
                : Array.Empty<Guid>();
            preferences = new Domain.Entities.UserPreferences(userId, initialFavorites);
            dbContext.UserPreferences.Add(preferences);
        }
        else if (request.FavoriteDeviceIds is not null)
        {
            var validatedFavoriteDeviceIds = await ResolveAccessibleFavoriteDeviceIdsAsync(
                userId,
                request.FavoriteDeviceIds,
                cancellationToken);
            preferences.SetFavoriteDeviceIds(validatedFavoriteDeviceIds);
        }

        if (request.CustomProperties is not null)
        {
            var serialized = JsonSerializer.Serialize(request.CustomProperties, JsonOptions);
            if (System.Text.Encoding.UTF8.GetByteCount(serialized) > MaxCustomPropertiesBytes)
            {
                throw new ArgumentException(
                    $"Custom properties exceed the maximum size of {MaxCustomPropertiesBytes} bytes.",
                    nameof(request));
            }

            preferences.UpdateCustomProperties(serialized);
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        var customProperties = DeserializeCustomProperties(preferences.CustomProperties);
        return new UserPreferencesResponse(preferences.FavoriteDeviceIds.ToArray(), customProperties);
    }

    private async Task<Guid[]> ResolveAccessibleFavoriteDeviceIdsAsync(
        Guid userId,
        IEnumerable<Guid> requestedFavoriteDeviceIds,
        CancellationToken cancellationToken)
    {
        var normalizedRequestedIds = requestedFavoriteDeviceIds
            .Where(static id => id != Guid.Empty)
            .Distinct()
            .ToArray();

        if (normalizedRequestedIds.Length == 0)
        {
            return [];
        }

        var accessibleFilter = await authorizationService.GetAccessibleDevicesFilterIgnoringTimeWindowsAsync(userId, cancellationToken);
        var accessibleIds = await dbContext.LogicalDevices
            .AsNoTracking()
            .Where(accessibleFilter)
            .Where(device => normalizedRequestedIds.Contains(device.Id))
            .Select(device => device.Id)
            .ToListAsync(cancellationToken);
        var accessibleIdSet = accessibleIds.ToHashSet();

        return normalizedRequestedIds
            .Where(accessibleIdSet.Contains)
            .ToArray();
    }

    private static IReadOnlyDictionary<string, object?> DeserializeCustomProperties(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, object?>();
        }

        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(json, JsonOptions);
            return dict ?? new Dictionary<string, object?>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, object?>();
        }
    }
}
