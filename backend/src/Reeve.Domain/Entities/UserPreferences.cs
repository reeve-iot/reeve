namespace Reeve.Domain.Entities;

public sealed class UserPreferences
{
    private readonly List<Guid> favoriteDeviceIds = [];

    private UserPreferences()
    {
    }

    public UserPreferences(Guid userId, IEnumerable<Guid>? favoriteDeviceIds = null)
    {
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        SetFavoriteDeviceIds(favoriteDeviceIds);
        CustomProperties = "{}";
    }

    public Guid UserId { get; private set; }

    public User User { get; private set; } = null!;

    public IReadOnlyCollection<Guid> FavoriteDeviceIds => favoriteDeviceIds;

    public string CustomProperties { get; private set; } = "{}";

    public void SetFavoriteDeviceIds(IEnumerable<Guid>? deviceIds)
    {
        favoriteDeviceIds.Clear();
        if (deviceIds is null)
        {
            return;
        }

        foreach (var deviceId in deviceIds.Where(static id => id != Guid.Empty).Distinct())
        {
            favoriteDeviceIds.Add(deviceId);
        }
    }

    public void UpdateCustomProperties(string serializedJson)
    {
        CustomProperties = string.IsNullOrWhiteSpace(serializedJson) ? "{}" : serializedJson;
    }
}
