using Reeve.PluginAuthoring.Values;

namespace Reeve.PluginAuthoring.Commands;

/// <summary>Immutable reverse map from a canonical value to a vendor wire value. An unmapped canonical
/// value yields false from TryToWire or throws from ToWire — never a fabricated wire value.</summary>
public sealed class WireMap<TCanonical>
    where TCanonical : notnull
{
    private readonly IReadOnlyDictionary<TCanonical, string> _reverse;

    internal WireMap(IReadOnlyDictionary<TCanonical, string> reverse)
    {
        _reverse = reverse;
    }

    /// <summary>The canonical values this map can translate (its declared inputs).</summary>
    public IReadOnlyCollection<TCanonical> CanonicalValues => (IReadOnlyCollection<TCanonical>)_reverse.Keys;

    /// <summary>The vendor wire values this map produces (its declared outputs).</summary>
    public IReadOnlyCollection<string> WireValues => (IReadOnlyCollection<string>)_reverse.Values;

    /// <summary>Tries to translate a canonical value to its vendor wire value.</summary>
    public bool TryToWire(TCanonical canonicalValue, out string wireValue)
    {
        if (canonicalValue is not null && _reverse.TryGetValue(canonicalValue, out var value))
        {
            wireValue = value;
            return true;
        }

        wireValue = default!;
        return false;
    }

    /// <summary>Strictly translates a canonical value to its vendor wire value, throwing a FormatException
    /// on an unmapped input. Use <see cref="TryToWire"/> for the non-throwing path.</summary>
    public string ToWire(TCanonical canonicalValue) =>
        TryToWire(canonicalValue, out var wire)
            ? wire
            : throw new FormatException(
                $"Canonical value '{canonicalValue}' has no declared wire form " +
                $"(declared inputs: {string.Join(", ", _reverse.Keys)}).");

    /// <summary>Translates a canonical value to its vendor wire value, or to the fallback when unmapped.</summary>
    public string ToWireOrDefault(TCanonical canonicalValue, string fallback) =>
        TryToWire(canonicalValue, out var wire) ? wire : fallback;
}

/// <summary>Factories and a fluent builder for <see cref="WireMap{TCanonical}"/> — the outbound
/// canonical → vendor wire maps a driver uses to build its <c>/set</c> payload.</summary>
public static class WireMap
{
    private const string DefaultOn = "ON";
    private const string DefaultOff = "OFF";

    /// <summary>Builds a toggle map from canonical <see cref="bool"/> to the vendor on/off wire strings.</summary>
    public static WireMap<bool> Toggle(string on = DefaultOn, string off = DefaultOff)
    {
        if (string.IsNullOrWhiteSpace(on))
        {
            throw new ArgumentException("On wire value must not be null or whitespace.", nameof(on));
        }

        if (string.IsNullOrWhiteSpace(off))
        {
            throw new ArgumentException("Off wire value must not be null or whitespace.", nameof(off));
        }

        return new WireMap<bool>(new Dictionary<bool, string> { [true] = on, [false] = off });
    }

    /// <summary>Inverts an inbound enum <see cref="ValueMap{TCanonical}"/> into a canonical → vendor wire map.
    /// Throws when two vendor tokens share one canonical token, since the reverse would be ambiguous.</summary>
    public static WireMap<string> Invert(ValueMap<string> inboundMap)
    {
        ArgumentNullException.ThrowIfNull(inboundMap);

        var reverse = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var vendor in inboundMap.VendorValues)
        {
            if (!inboundMap.TryMap(vendor, out var canonical))
            {
                continue;
            }

            if (!reverse.TryAdd(canonical, vendor))
            {
                throw new ArgumentException(
                    $"Inbound map is not invertible: canonical token '{canonical}' is produced by more " +
                    $"than one vendor token (e.g. '{reverse[canonical]}' and '{vendor}'), so the wire " +
                    "direction is ambiguous. Build a dedicated outbound map with WireMap.Tokens(...).",
                    nameof(inboundMap));
            }
        }

        return new WireMap<string>(reverse);
    }

    /// <summary>Starts building an enum-token wire map directly. The canonical input side is validated
    /// against the supplied <c>*Tokens.All</c> set, so an input can never be a non-canonical string.</summary>
    public static TokenWireMapBuilder Tokens(IReadOnlyCollection<string> canonicalTokens) => new(canonicalTokens);

    /// <summary>Fluent builder for an enum-token wire map whose canonical input side is validated
    /// against a contract <c>*Tokens.All</c> set.</summary>
    public sealed class TokenWireMapBuilder
    {
        private readonly Dictionary<string, string> _reverse = new(StringComparer.Ordinal);
        private readonly HashSet<string> _allowedCanonicalTokens;

        internal TokenWireMapBuilder(IReadOnlyCollection<string> canonicalTokens)
        {
            ArgumentNullException.ThrowIfNull(canonicalTokens);
            if (canonicalTokens.Count == 0)
            {
                throw new ArgumentException(
                    "Canonical token set must not be empty; pass a *Tokens.All set.",
                    nameof(canonicalTokens));
            }

            _allowedCanonicalTokens = new HashSet<string>(canonicalTokens, StringComparer.Ordinal);
        }

        /// <summary>Declares that a canonical token is sent as the given vendor wire token.</summary>
        public TokenWireMapBuilder Map(string canonicalToken, string wireToken)
        {
            ArgumentNullException.ThrowIfNull(canonicalToken);
            ArgumentNullException.ThrowIfNull(wireToken);

            if (!_allowedCanonicalTokens.Contains(canonicalToken))
            {
                throw new ArgumentException(
                    $"'{canonicalToken}' is not a canonical token for this capability " +
                    $"(allowed: {string.Join(", ", _allowedCanonicalTokens)}). " +
                    "The canonical side of a wire map must be a *Tokens constant, never a vendor string.",
                    nameof(canonicalToken));
            }

            if (!_reverse.TryAdd(canonicalToken, wireToken))
            {
                throw new ArgumentException(
                    $"Canonical token '{canonicalToken}' is already mapped.", nameof(canonicalToken));
            }

            return this;
        }

        /// <summary>Builds the immutable canonical-token → vendor-token wire map.</summary>
        public WireMap<string> Build()
        {
            if (_reverse.Count == 0)
            {
                throw new InvalidOperationException("A wire map must declare at least one canonical→vendor pair.");
            }

            return new WireMap<string>(new Dictionary<string, string>(_reverse, StringComparer.Ordinal));
        }
    }
}
