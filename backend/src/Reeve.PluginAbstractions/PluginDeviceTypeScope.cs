using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginAbstractions;

/// <summary>The single normalization rule for plugin device-type scoping: name-only and case-insensitive,
/// rejecting ordinal strings and unknown names.</summary>
public sealed class PluginDeviceTypeScope
{
    /// <summary>Sentinel: absent/empty deviceTypes means ALL types, NOT deny-all.</summary>
    public static readonly PluginDeviceTypeScope AllTypes = new(isAllTypes: true, Array.Empty<DeviceType>());

    /// <summary>Sentinel: a specific requested set narrowed down to NOTHING. Distinct from <see cref="AllTypes"/>,
    /// because an empty granted subset of a non-empty request must fail CLOSED.</summary>
    public static readonly PluginDeviceTypeScope NoTypes = new(isAllTypes: false, Array.Empty<DeviceType>());

    private readonly HashSet<DeviceType> allowed;

    private PluginDeviceTypeScope(bool isAllTypes, IReadOnlyCollection<DeviceType> types)
    {
        IsAllTypes = isAllTypes;
        allowed = new HashSet<DeviceType>(types);
    }

    public bool IsAllTypes { get; }

    public IReadOnlyCollection<DeviceType> AllowedTypes => allowed;

    /// <summary>Parse ONE manifest device-type token by NAME, case-insensitively. NEVER compares by ordinal, and
    /// the caller fails the release closed on false.</summary>
    public static bool TryParseName(string? token, out DeviceType type)
    {
        type = default;
        if (string.IsNullOrWhiteSpace(token)) return false;
        var t = token.Trim();
        if (t.Length > 0 && (char.IsDigit(t[0]) || t[0] == '-' || t[0] == '+')) return false;
        return Enum.TryParse(t, ignoreCase: true, out type) && Enum.IsDefined(type);
    }

    /// <summary>Build a scope from already-parsed canonical types. Empty yields the AllTypes sentinel.</summary>
    public static PluginDeviceTypeScope From(IReadOnlyCollection<DeviceType> types)
        => types is null || types.Count == 0 ? AllTypes : new PluginDeviceTypeScope(false, types);

    /// <summary>The single device-type clamp, shared by runtime enforcement and the management oracle. An empty
    /// granted set of a SPECIFIC request yields <see cref="NoTypes"/>, never the all-types sentinel.</summary>
    public static PluginDeviceTypeScope Clamp(IReadOnlyCollection<string>? granted, IReadOnlyCollection<string>? requested)
    {
        if (requested is null || requested.Count == 0)
            return FromNames(granted ?? Array.Empty<string>());
        var requestedSet = new HashSet<string>(requested, StringComparer.OrdinalIgnoreCase);
        var scope = FromNames((granted ?? Array.Empty<string>()).Where(requestedSet.Contains).ToArray());
        return scope.IsAllTypes ? NoTypes : scope;
    }

    /// <summary>Build a scope from canonical NAME strings (already validated). Empty → AllTypes.</summary>
    public static PluginDeviceTypeScope FromNames(IReadOnlyCollection<string> names)
    {
        if (names is null || names.Count == 0) return AllTypes;
        var set = new List<DeviceType>(names.Count);
        foreach (var n in names)
            if (TryParseName(n, out var dt)) set.Add(dt);
        return From(set);
    }

    /// <summary>Canonical PascalCase names for persistence/UI (empty when IsAllTypes).</summary>
    public IReadOnlyCollection<string> ToNames() => allowed.Select(t => t.ToString()).ToArray();

    /// <summary>Does this scope admit a device whose STORED type is the free-form lowercase string? The stored
    /// value is normalized by NAME; an unparseable one is NOT admitted.</summary>
    public bool Admits(string? storedDeviceType)
    {
        if (IsAllTypes) return true;
        return TryParseName(storedDeviceType, out var dt) && allowed.Contains(dt);
    }
}
