namespace Reeve.PluginAuthoring.Values;

/// <summary>An immutable FORWARD-only map from vendor wire values to canonical values. It never emits a vendor
/// token as a canonical value, and an unrecognised input is never silently fabricated into one.</summary>
public sealed class ValueMap<TCanonical>
{
    private readonly IReadOnlyDictionary<string, TCanonical> _forward;

    internal ValueMap(IReadOnlyDictionary<string, TCanonical> forward)
    {
        _forward = forward;
    }

    /// <summary>The canonical values this map can produce (its declared outputs).</summary>
    public IReadOnlyCollection<TCanonical> CanonicalValues => (IReadOnlyCollection<TCanonical>)_forward.Values;

    /// <summary>The vendor values this map recognises (its declared inputs).</summary>
    public IReadOnlyCollection<string> VendorValues => (IReadOnlyCollection<string>)_forward.Keys;

    /// <summary>Tries to map a vendor value to its canonical value.</summary>
    public bool TryMap(string? vendorValue, out TCanonical canonical)
    {
        if (vendorValue is not null && _forward.TryGetValue(vendorValue.Trim(), out var value))
        {
            canonical = value;
            return true;
        }

        canonical = default!;
        return false;
    }

    /// <summary>Strictly maps a vendor value, throwing <see cref="FormatException"/> on an unrecognised input.
    /// Use <see cref="TryMap"/> for the non-throwing path.</summary>
    public TCanonical Map(string? vendorValue) =>
        TryMap(vendorValue, out var canonical)
            ? canonical
            : throw new FormatException(
                $"Vendor value '{vendorValue}' is not mapped (declared inputs: {string.Join(", ", _forward.Keys)}).");

    /// <summary>Maps a vendor value, or returns <paramref name="fallback"/> when the input is unrecognised.</summary>
    public TCanonical MapOrDefault(string? vendorValue, TCanonical fallback) =>
        TryMap(vendorValue, out var canonical) ? canonical : fallback;
}
