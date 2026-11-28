namespace Reeve.Domain.Entities;

public enum CommandExecutionStatus
{
    Pending = 0,
    Accepted = 1,
    Succeeded = 2,
    Failed = 3,
    TimedOut = 4
}

public enum IntegrationKind
{
    Oidc = 2,
    MatterBridge = 5
}

public enum IntegrationHealthStatus
{
    Unknown = 0,
    Healthy = 1,
    Degraded = 2,
    Unhealthy = 3,
    NotConfigured = 4,
    ConfiguredNotChecked = 5
}


public sealed class Home
{
    private readonly List<Room> rooms = [];

    private Home()
    {
    }

    public Home(Guid id, string name, DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Home id is required.", nameof(id)) : id;
        Name = NormalizeName(name);
        CreatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public string Name { get; private set; } = null!;

    public double? Latitude { get; private set; }

    public double? Longitude { get; private set; }

    public double RadiusMeters { get; private set; } = 100;

    public string TimeZoneId { get; private set; } = "Etc/UTC";

    public string? Locale { get; private set; }

    public string? Currency { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public IReadOnlyCollection<Room> Rooms => rooms;

    public void Rename(string name)
    {
        Name = NormalizeName(name);
    }

    public void UpdateLocation(double? latitude, double? longitude, double radiusMeters)
    {
        if ((latitude is null) != (longitude is null))
        {
            throw new ArgumentException("A home location needs both a latitude and a longitude, or neither.");
        }

        Latitude = latitude;
        Longitude = longitude;
        RadiusMeters = radiusMeters > 0 ? radiusMeters : throw new ArgumentException("Radius must be positive.");
    }

    public void SetTimeZone(string? timeZoneId)
    {
        TimeZoneId = string.IsNullOrWhiteSpace(timeZoneId) ? "Etc/UTC" : timeZoneId.Trim();
    }

    public void SetLocaleAndCurrency(string? locale, string? currency)
    {
        Locale = string.IsNullOrWhiteSpace(locale) ? null : locale.Trim();
        Currency = string.IsNullOrWhiteSpace(currency) ? null : currency.Trim();
    }

    private static string NormalizeName(string value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Name is required.", nameof(value))
            : value.Trim();
    }
}

public sealed class Room
{
    public static IEqualityComparer<string> NameComparer { get; } = new LowercaseNameComparer();

    private Room()
    {
    }

    public Room(Guid id, Guid homeId, string name, int sortOrder, string? icon, DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Room id is required.", nameof(id)) : id;
        HomeId = homeId == Guid.Empty ? throw new ArgumentException("Home id is required.", nameof(homeId)) : homeId;
        Name = NormalizeName(name);
        SortOrder = sortOrder;
        Icon = NormalizeOptional(icon);
        CreatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid HomeId { get; private set; }

    public Home Home { get; private set; } = null!;

    public string Name { get; private set; } = null!;

    public int SortOrder { get; private set; }

    public string? Icon { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public void UpdateMetadata(string name, int sortOrder, string? icon)
    {
        Name = NormalizeName(name);
        SortOrder = sortOrder;
        Icon = NormalizeOptional(icon);
    }

    private static string NormalizeName(string value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Name is required.", nameof(value))
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private sealed class LowercaseNameComparer : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y) =>
            string.Equals(x?.ToLowerInvariant(), y?.ToLowerInvariant(), StringComparison.Ordinal);

        public int GetHashCode(string obj) => StringComparer.Ordinal.GetHashCode(obj.ToLowerInvariant());
    }
}

public sealed class IntegrationStatus
{
    private IntegrationStatus()
    {
    }

    public IntegrationStatus(Guid id, IntegrationKind kind, IntegrationHealthStatus healthStatus, DateTimeOffset? lastSuccessfulCheckAtUtc, string? message)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Integration status id is required.", nameof(id)) : id;
        Kind = kind;
        HealthStatus = healthStatus;
        LastSuccessfulCheckAtUtc = lastSuccessfulCheckAtUtc;
        Message = NormalizeOptional(message);
    }

    public IntegrationStatus(Guid id, Guid pluginInstanceId, IntegrationHealthStatus healthStatus, DateTimeOffset? lastSuccessfulCheckAtUtc, string? message)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Integration status id is required.", nameof(id)) : id;
        PluginInstanceId = pluginInstanceId == Guid.Empty ? throw new ArgumentException("Plugin instance id is required.", nameof(pluginInstanceId)) : pluginInstanceId;
        HealthStatus = healthStatus;
        LastSuccessfulCheckAtUtc = lastSuccessfulCheckAtUtc;
        Message = NormalizeOptional(message);
    }

    public Guid Id { get; private set; }

    public IntegrationKind? Kind { get; private set; }

    public Guid? PluginInstanceId { get; private set; }

    public IntegrationHealthStatus HealthStatus { get; private set; }

    public DateTimeOffset? LastSuccessfulCheckAtUtc { get; private set; }

    public string? Message { get; private set; }

    public void Update(IntegrationHealthStatus healthStatus, DateTimeOffset? lastSuccessfulCheckAtUtc, string? message)
    {
        HealthStatus = healthStatus;
        LastSuccessfulCheckAtUtc = lastSuccessfulCheckAtUtc;
        Message = NormalizeOptional(message);
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

public sealed class AuditEntry
{
    private AuditEntry()
    {
    }

    public AuditEntry(Guid id, Guid? userId, string eventType, string scope, string description, string? metadataJson, DateTimeOffset createdAtUtc)
    {
        Id = id == Guid.Empty ? throw new ArgumentException("Audit entry id is required.", nameof(id)) : id;
        UserId = userId;
        EventType = NormalizeRequired(eventType, nameof(eventType));
        Scope = NormalizeRequired(scope, nameof(scope));
        Description = NormalizeRequired(description, nameof(description));
        MetadataJson = NormalizeOptional(metadataJson);
        CreatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }

    public Guid? UserId { get; private set; }

    public string EventType { get; private set; } = null!;

    public string Scope { get; private set; } = null!;

    public string Description { get; private set; } = null!;

    public string? MetadataJson { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}




