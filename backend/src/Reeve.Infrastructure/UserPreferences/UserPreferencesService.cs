using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Authorization;
using Reeve.Application.UserPreferences;
using Reeve.Contracts;
using Reeve.Infrastructure.Changes;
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

        return preferences is null
            ? new UserPreferencesResponse([], new Dictionary<string, object?>())
            : await ToResponseAsync(preferences, cancellationToken);
    }

    public async Task<UserPreferencesResponse> UpdateAsync(Guid userId, UpdateUserPreferencesRequest request, CancellationToken cancellationToken = default)
    {
        var favorites = request.FavoriteDeviceIds is null
            ? null
            : await ResolveAccessibleFavoriteDeviceIdsAsync(userId, request.FavoriteDeviceIds, cancellationToken);

        return await ChangeAsync(
            userId,
            preferences =>
            {
                if (favorites is not null)
                {
                    preferences.SetFavoriteDeviceIds(favorites);
                }

                if (request.CustomProperties is not null)
                {
                    MergeCustomProperties(preferences, request.CustomProperties);
                }
            },
            cancellationToken);
    }

    public async Task<UserPreferencesResponse> AddFavoriteAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken = default)
    {
        var accessible = await ResolveAccessibleFavoriteDeviceIdsAsync(userId, [deviceId], cancellationToken);

        return await ChangeAsync(
            userId,
            preferences => preferences.SetFavoriteDeviceIds([.. preferences.FavoriteDeviceIds, .. accessible]),
            cancellationToken);
    }

    public Task<UserPreferencesResponse> RemoveFavoriteAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken = default) =>
        ChangeAsync(
            userId,
            preferences => preferences.SetFavoriteDeviceIds([.. preferences.FavoriteDeviceIds.Where(id => id != deviceId)]),
            cancellationToken);

    private async Task<UserPreferencesResponse> ChangeAsync(
        Guid userId,
        Action<Domain.Entities.UserPreferences> change,
        CancellationToken cancellationToken)
    {
        if (!await dbContext.Users.AnyAsync(entity => entity.Id == userId, cancellationToken))
        {
            throw new InvalidOperationException($"User '{userId}' not found.");
        }

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var preferences = await LockAsync(userId, cancellationToken);
        change(preferences);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return await ToResponseAsync(preferences, cancellationToken);
    }

    private async Task<Domain.Entities.UserPreferences> LockAsync(Guid userId, CancellationToken cancellationToken)
    {
        await dbContext.WritingAsync(ChangeSet.Of(new Change(ChangeKind.Preferences, userId)), () => dbContext.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO auth.user_preferences ("UserId", favorite_device_ids)
             VALUES ({userId}, '[]')
             ON CONFLICT ("UserId") DO NOTHING
             """,
            cancellationToken));

        var locked = await dbContext.UserPreferences
            .FromSql($"""SELECT * FROM auth.user_preferences WHERE "UserId" = {userId} FOR NO KEY UPDATE""")
            .ToListAsync(cancellationToken);

        return locked.Single();
    }

    private async Task<UserPreferencesResponse> ToResponseAsync(
        Domain.Entities.UserPreferences preferences,
        CancellationToken cancellationToken)
    {
        var favorites = await ResolveAccessibleFavoriteDeviceIdsAsync(
            preferences.UserId,
            preferences.FavoriteDeviceIds,
            cancellationToken);

        return new UserPreferencesResponse(favorites, DeserializeCustomProperties(preferences.CustomProperties));
    }

    private static void MergeCustomProperties(
        Domain.Entities.UserPreferences preferences,
        IReadOnlyDictionary<string, object?> changes)
    {
        var merged = DeserializeCustomProperties(preferences.CustomProperties);
        foreach (var (key, value) in changes)
        {
            merged[key] = value;
        }

        var serialized = JsonSerializer.Serialize(merged, JsonOptions);
        if (System.Text.Encoding.UTF8.GetByteCount(serialized) > MaxCustomPropertiesBytes)
        {
            throw new ArgumentException(
                $"Custom properties exceed the maximum size of {MaxCustomPropertiesBytes} bytes.",
                nameof(changes));
        }

        preferences.UpdateCustomProperties(serialized);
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

    private static Dictionary<string, object?> DeserializeCustomProperties(string? json)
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
