namespace Reeve.Domain.Entities;

public sealed class DiscoveredCandidate
{
    private DiscoveredCandidate() { }

    public DiscoveredCandidate(
        Guid id,
        string type,
        string identifier,
        string? suggestedPluginTypeId,
        DateTimeOffset firstSeenUtc,
        DateTimeOffset lastSeenUtc,
        DateTimeOffset expiresAtUtc)
    {
        Id = id;
        Type = string.IsNullOrWhiteSpace(type) ? throw new ArgumentException("Type is required.", nameof(type)) : type;
        Identifier = string.IsNullOrWhiteSpace(identifier) ? throw new ArgumentException("Identifier is required.", nameof(identifier)) : identifier;
        SuggestedPluginTypeId = suggestedPluginTypeId;
        FirstSeenUtc = firstSeenUtc;
        LastSeenUtc = lastSeenUtc;
        ExpiresAtUtc = expiresAtUtc;
    }

    public Guid Id { get; private set; }

    public string Type { get; private set; } = null!;

    public string Identifier { get; private set; } = null!;

    public string? SuggestedPluginTypeId { get; private set; }

    public DateTimeOffset FirstSeenUtc { get; private set; }

    public DateTimeOffset LastSeenUtc { get; private set; }

    public DateTimeOffset ExpiresAtUtc { get; private set; }

    public DateTimeOffset? DismissedAtUtc { get; private set; }

    public static string MetadataKey(string type, string identifier)
    {
        var safe = new System.Text.StringBuilder(identifier.Length);
        foreach (var c in identifier)
        {
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                || c == '.' || c == '_' || c == '-')
            {
                safe.Append(c);
            }
            else
            {
                safe.Append('_');
            }
        }
        return $"{type}/{safe}";
    }

    public void UpdateSeen(DateTimeOffset lastSeenUtc, DateTimeOffset expiresAtUtc, string? suggestedPluginTypeId)
    {
        LastSeenUtc = lastSeenUtc;
        ExpiresAtUtc = expiresAtUtc;
        SuggestedPluginTypeId = suggestedPluginTypeId;
    }

    public void Dismiss(DateTimeOffset dismissedAtUtc)
    {
        DismissedAtUtc = dismissedAtUtc;
    }
}

public sealed class NodeHardwareInventoryItem
{
    private NodeHardwareInventoryItem() { }

    public NodeHardwareInventoryItem(
        Guid id,
        string nodeName,
        string deviceKind,
        string devicePath,
        string? label,
        string? attributesJson,
        DateTimeOffset firstSeenUtc,
        DateTimeOffset lastSeenUtc)
    {
        Id = id;
        NodeName = string.IsNullOrWhiteSpace(nodeName) ? throw new ArgumentException("NodeName is required.", nameof(nodeName)) : nodeName;
        DeviceKind = string.IsNullOrWhiteSpace(deviceKind) ? throw new ArgumentException("DeviceKind is required.", nameof(deviceKind)) : deviceKind;
        DevicePath = string.IsNullOrWhiteSpace(devicePath) ? throw new ArgumentException("DevicePath is required.", nameof(devicePath)) : devicePath;
        Label = label;
        AttributesJson = attributesJson;
        FirstSeenUtc = firstSeenUtc;
        LastSeenUtc = lastSeenUtc;
    }

    public Guid Id { get; private set; }

    public string NodeName { get; private set; } = null!;

    public string DeviceKind { get; private set; } = null!;

    public string DevicePath { get; private set; } = null!;

    public string? Label { get; private set; }

    public string? AttributesJson { get; private set; }

    public DateTimeOffset FirstSeenUtc { get; private set; }

    public DateTimeOffset LastSeenUtc { get; private set; }

    public void UpdateSeen(DateTimeOffset lastSeenUtc, string? label, string? attributesJson)
    {
        if (lastSeenUtc > LastSeenUtc)
        {
            LastSeenUtc = lastSeenUtc;
        }
        if (label is not null)
        {
            Label = label;
        }
        if (attributesJson is not null)
        {
            AttributesJson = attributesJson;
        }
    }
}
