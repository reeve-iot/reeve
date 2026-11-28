using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginAuthoring.Commands;

/// <summary>Thin, read-only walker over a canonical <see cref="DeviceCommand"/>: resolves a capability value
/// and optionally translates it to a vendor wire value via a <see cref="WireMap{TCanonical}"/>/converter. Read-only — never sends/persists; keys match ordinally, first match wins.</summary>
public readonly struct DeviceCommandReader
{
    private readonly DeviceCommand _command;

    /// <summary>Wraps a canonical <see cref="DeviceCommand"/> for reading.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is null.</exception>
    public DeviceCommandReader(DeviceCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        _command = command;
    }

    /// <summary>The canonical device type the command targets.</summary>
    public DeviceType DeviceType => _command.DeviceType;

    /// <summary>The canonical capability values carried by the command.</summary>
    public IReadOnlyList<DeviceCommandValue> Values => _command.Values;

    /// <summary>Whether the command carries a value for <paramref name="key"/>.</summary>
    public bool Has(string key) => TryGet(key, out _);

    /// <summary>Tries to get the <see cref="DeviceCommandValue"/> for <paramref name="key"/>.</summary>
    public bool TryGet(string key, out DeviceCommandValue value)
    {
        if (key is not null)
        {
            foreach (var candidate in _command.Values)
            {
                if (string.Equals(candidate.Key, key, StringComparison.Ordinal))
                {
                    value = candidate;
                    return true;
                }
            }
        }

        value = null!;
        return false;
    }

    /// <summary>Reads the canonical <see cref="bool"/> for a <see cref="CapabilityKind.Toggle"/> at
    /// <paramref name="key"/>. Null when absent or wrong kind — never a guess.</summary>
    public bool? GetToggle(string key) =>
        TryGet(key, out var value) && value.Kind == CapabilityKind.Toggle ? value.BoolValue : null;

    /// <summary>Reads the canonical token for a <see cref="CapabilityKind.Enum"/> at <paramref name="key"/>.
    /// Null when absent or wrong kind.</summary>
    public string? GetToken(string key) =>
        TryGet(key, out var value) && value.Kind == CapabilityKind.Enum ? value.TokenValue : null;

    /// <summary>Reads the canonical-unit number for a <see cref="CapabilityKind.Number"/> at <paramref name="key"/>.
    /// Null when absent or wrong kind.</summary>
    public double? GetNumber(string key) =>
        TryGet(key, out var value) && value.Kind == CapabilityKind.Number ? value.NumberValue : null;

    /// <summary>Reads the canonical text for a <see cref="CapabilityKind.Text"/> at <paramref name="key"/>.
    /// Null when absent or wrong kind.</summary>
    public string? GetText(string key) =>
        TryGet(key, out var value) && value.Kind == CapabilityKind.Text ? value.TextValue : null;

    /// <summary>Reads the driver-supplied option for a <see cref="CapabilityKind.OpenEnum"/> at <paramref name="key"/>
    /// (wire-identical to Text). Null when absent or wrong kind.</summary>
    public string? GetOpenEnumText(string key) =>
        TryGet(key, out var value) && value.Kind == CapabilityKind.OpenEnum ? value.TextValue : null;

    /// <summary>Reads the chosen tokens for a <see cref="CapabilityKind.TokenSet"/> at <paramref name="key"/>.
    /// Null when absent or wrong kind — distinct from an EMPTY set, which the sender meant.</summary>
    public IReadOnlyList<string>? GetTokenSet(string key) =>
        TryGet(key, out var value) && value.Kind == CapabilityKind.TokenSet ? value.TokensValue : null;

    /// <summary>Reads the canonical <see cref="ColorValue"/> for a <see cref="CapabilityKind.Color"/> at
    /// <paramref name="key"/>. Null when absent or wrong kind.</summary>
    public ColorValue? GetColor(string key) =>
        TryGet(key, out var value) && value.Kind == CapabilityKind.Color ? value.ColorValue : null;

    /// <summary>Resolves the canonical <see cref="bool"/> at <paramref name="key"/> and translates it via
    /// <paramref name="wireMap"/> (which must not be null). Null when absent/wrong kind; throws only if a PRESENT value has no declared wire form.</summary>
    public string? GetToggleWire(string key, WireMap<bool> wireMap)
    {
        ArgumentNullException.ThrowIfNull(wireMap);
        var canonical = GetToggle(key);
        return canonical.HasValue ? wireMap.ToWire(canonical.Value) : null;
    }

    /// <summary>Resolves the canonical token at <paramref name="key"/> and translates it via <paramref name="wireMap"/>
    /// (which must not be null). Null when absent/wrong kind; throws only if a present token has no declared wire form.</summary>
    public string? GetTokenWire(string key, WireMap<string> wireMap)
    {
        ArgumentNullException.ThrowIfNull(wireMap);
        var canonical = GetToken(key);
        return canonical is not null ? wireMap.ToWire(canonical) : null;
    }

    /// <summary>Resolves the canonical-unit number at <paramref name="key"/> and runs it through
    /// <paramref name="converter"/> (non-null) to the vendor unit, e.g. <see cref="Reeve.PluginAuthoring.Units.UnitConverters.KelvinToMireds(double)"/>. Null when absent or not a number.</summary>
    public TResult? GetNumberWire<TResult>(string key, Func<double, TResult> converter)
        where TResult : struct
    {
        ArgumentNullException.ThrowIfNull(converter);
        var canonical = GetNumber(key);
        return canonical.HasValue ? converter(canonical.Value) : null;
    }
}
