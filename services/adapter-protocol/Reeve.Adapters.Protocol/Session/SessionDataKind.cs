namespace Reeve.Adapters.Protocol.Session;

/// <summary>Explicit sub-discriminator for a DATA frame: the payload models overlap structurally, so a shape
/// heuristic cannot disambiguate them. A free string, OPEN by design, camelCase, optional and DATA-only.</summary>
public static class SessionDataKinds
{
    /// <summary>The DATA frame carries a <see cref="DeviceStateMessage"/> (incremental telemetry).</summary>
    public const string State = "state";

    /// <summary>The DATA frame carries a <see cref="DiscoveredDeviceMessage"/> (a discovered device).</summary>
    public const string Discovered = "discovered";

    /// <summary>The DATA frame carries an <see cref="AdapterHealthMessage"/> (self-reported adapter health).</summary>
    public const string Health = "health";

    /// <summary>The well-known generic data kinds this core assembly produces/consumes (downstream kinds are NOT listed here).</summary>
    public static readonly IReadOnlySet<string> WellKnown = new HashSet<string>(StringComparer.Ordinal)
    {
        State, Discovered, Health
    };

    /// <summary>True when <paramref name="dataKind"/> is one of the three well-known GENERIC kinds (not a downstream/Matter kind).</summary>
    public static bool IsWellKnown(string? dataKind) => dataKind is not null && WellKnown.Contains(dataKind);
}
