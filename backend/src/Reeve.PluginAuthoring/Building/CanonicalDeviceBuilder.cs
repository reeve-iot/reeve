using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginAuthoring.Building;

/// <summary>Entry point for the ergonomic typed canonical-<c>*Device</c> builders: lets a driver write intent
/// instead of a long positional constructor, always emitting a real <see cref="CanonicalDevice"/> — never a free-form dictionary. Inputs must already be canonical values (not vendor-raw); a convenience, not a trust/enforcement boundary.</summary>
public static class CanonicalDeviceBuilder
{
    /// <summary>Begins building a <see cref="LightDevice"/>.</summary>
    public static LightDeviceBuilder Light(Guid id, string sourceId, string friendlyName) =>
        new(id, sourceId, friendlyName);

    /// <summary>Begins building an <see cref="OutletDevice"/>.</summary>
    public static OutletDeviceBuilder Outlet(Guid id, string sourceId, string friendlyName) =>
        new(id, sourceId, friendlyName);

    /// <summary>Begins building a <see cref="ClimateDevice"/>.</summary>
    public static ClimateDeviceBuilder Climate(Guid id, string sourceId, string friendlyName) =>
        new(id, sourceId, friendlyName);

    /// <summary>Begins building a <see cref="MediaPlayerDevice"/> (the shared helper for the cast/dlna/sonos media family).</summary>
    public static MediaPlayerDeviceBuilder MediaPlayer(Guid id, string sourceId, string friendlyName) =>
        new(id, sourceId, friendlyName);

    /// <summary>Begins building a read-only <see cref="SensorDevice"/>.</summary>
    public static SensorDeviceBuilder Sensor(Guid id, string sourceId, string friendlyName) =>
        new(id, sourceId, friendlyName);
}

/// <summary>Base for the typed canonical-device builders: holds the shared identity/online/timestamp/unmapped
/// fields so per-type builders only express capabilities.</summary> <typeparam name="TSelf">The concrete builder type, for fluent chaining.</typeparam>
public abstract class CanonicalDeviceBuilderBase<TSelf>
    where TSelf : CanonicalDeviceBuilderBase<TSelf>
{
    /// <summary>The logical/source device identifier.</summary>
    protected Guid Id { get; }

    /// <summary>The <c>DeviceSource</c> identifier that produced this normalised view.</summary>
    protected string SourceId { get; }

    /// <summary>Human-friendly device name.</summary>
    protected string FriendlyName { get; }

    /// <summary>Whether the source is currently reachable. Defaults to <see langword="true"/>.</summary>
    protected bool OnlineValue { get; private set; } = true;

    /// <summary>When this state was last updated, if known.</summary>
    protected DateTimeOffset? LastUpdateUtcValue { get; private set; }

    /// <summary>The explicit raw escape hatch; <see langword="null"/> until added.</summary>
    protected List<CanonicalUnmappedProperty>? UnmappedPropertyList { get; private set; }

    /// <summary>Creates a builder with the inherited identity fields.</summary>
    protected CanonicalDeviceBuilderBase(Guid id, string sourceId, string friendlyName)
    {
        Id = id;
        SourceId = sourceId ?? throw new ArgumentNullException(nameof(sourceId));
        FriendlyName = friendlyName ?? throw new ArgumentNullException(nameof(friendlyName));
    }

    /// <summary>Sets whether the source is currently reachable.</summary>
    /// <returns>This builder, for chaining.</returns>
    public TSelf Online(bool online = true)
    {
        OnlineValue = online;
        return (TSelf)this;
    }

    /// <summary>Marks the source offline (shorthand for <c>Online(false)</c>).</summary>
    /// <returns>This builder, for chaining.</returns>
    public TSelf Offline()
    {
        OnlineValue = false;
        return (TSelf)this;
    }

    /// <summary>Sets the last-update timestamp.</summary>
    /// <returns>This builder, for chaining.</returns>
    public TSelf LastUpdated(DateTimeOffset? lastUpdateUtc)
    {
        LastUpdateUtcValue = lastUpdateUtc;
        return (TSelf)this;
    }

    /// <summary>Adds a single raw unmapped property — a vendor field with no canonical capability.</summary>
    /// <returns>This builder, for chaining.</returns>
    public TSelf AddUnmapped(CanonicalUnmappedProperty property)
    {
        ArgumentNullException.ThrowIfNull(property);
        (UnmappedPropertyList ??= []).Add(property);
        return (TSelf)this;
    }

    /// <summary>Adds several raw unmapped properties.</summary>
    /// <returns>This builder, for chaining.</returns>
    public TSelf AddUnmapped(IEnumerable<CanonicalUnmappedProperty> properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        (UnmappedPropertyList ??= []).AddRange(properties);
        return (TSelf)this;
    }

    private protected IReadOnlyList<CanonicalUnmappedProperty>? UnmappedOrNull =>
        UnmappedPropertyList is { Count: > 0 } ? UnmappedPropertyList : null;
}
