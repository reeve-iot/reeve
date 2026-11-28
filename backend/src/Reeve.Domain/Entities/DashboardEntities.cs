namespace Reeve.Domain.Entities;

public sealed class UserDashboard
{
    private UserDashboard()
    {
    }

    public UserDashboard(Guid id, Guid userId, string name, string definitionJson, int sortOrder, DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Dashboard id is required.", nameof(id)) : id;
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        Name = NormalizeRequired(name, nameof(name));
        DefinitionJson = NormalizeRequired(definitionJson, nameof(definitionJson));
        SortOrder = sortOrder;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid UserId { get; private set; }

    public string Name { get; private set; } = null!;

    public string DefinitionJson { get; private set; } = null!;

    public int SortOrder { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void Update(string name, string definitionJson, int sortOrder, DateTimeOffset now)
    {
        Name = NormalizeRequired(name, nameof(name));
        DefinitionJson = NormalizeRequired(definitionJson, nameof(definitionJson));
        SortOrder = sortOrder;
        UpdatedAtUtc = now;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed class SharedDashboard
{
    private SharedDashboard()
    {
    }

    public SharedDashboard(Guid id, string name, string definitionJson, bool isDefault, DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Dashboard id is required.", nameof(id)) : id;
        Name = NormalizeRequired(name, nameof(name));
        DefinitionJson = NormalizeRequired(definitionJson, nameof(definitionJson));
        IsDefault = isDefault;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; } = null!;

    public string DefinitionJson { get; private set; } = null!;

    public bool IsDefault { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void Update(string name, string definitionJson, DateTimeOffset now)
    {
        Name = NormalizeRequired(name, nameof(name));
        DefinitionJson = NormalizeRequired(definitionJson, nameof(definitionJson));
        UpdatedAtUtc = now;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }
}

public sealed class UserPinnedDashboard
{
    private UserPinnedDashboard()
    {
    }

    public UserPinnedDashboard(Guid userId, Guid sharedDashboardId, int sortOrder)
    {
        UserId = userId == Guid.Empty ? throw new ArgumentException("User id is required.", nameof(userId)) : userId;
        SharedDashboardId = sharedDashboardId == Guid.Empty ? throw new ArgumentException("Shared dashboard id is required.", nameof(sharedDashboardId)) : sharedDashboardId;
        SortOrder = sortOrder;
    }

    public Guid UserId { get; private set; }

    public Guid SharedDashboardId { get; private set; }

    public int SortOrder { get; private set; }

    public void SetSortOrder(int order)
    {
        SortOrder = order;
    }
}
