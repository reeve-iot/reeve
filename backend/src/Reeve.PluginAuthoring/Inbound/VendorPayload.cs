using System.Text.Json;
using Reeve.PluginAuthoring.Values;

namespace Reeve.PluginAuthoring.Inbound;

/// <summary>A read-only view over a parsed vendor JSON state message. A convenience, not a trust boundary: it holds
/// no vendor vocabulary, and the wrapped element is borrowed, so the caller owns the JsonDocument lifetime.</summary>
public readonly struct VendorPayload
{
    private readonly JsonElement _root;
    private readonly bool _isObject;

    /// <summary>Wraps an already-parsed vendor payload object.</summary>
    /// <param name="root">The root <see cref="JsonElement"/> of the parsed vendor message.</param>
    public VendorPayload(JsonElement root)
    {
        _root = root;
        _isObject = root.ValueKind == JsonValueKind.Object;
    }

    /// <summary>Parses a raw vendor payload string into a disposable owner; dispose it when done, since it owns the
    /// <see cref="JsonDocument"/>. Throws <see cref="JsonException"/> on invalid JSON.</summary>
    public static Owned Parse(string json)
    {
        var document = JsonDocument.Parse(json);
        return new Owned(document);
    }

    /// <summary>Whether the wrapped payload is a JSON object (the only readable shape).</summary>
    public bool IsObject => _isObject;

    /// <summary>Whether the payload contains a non-null value at <paramref name="key"/>.</summary>
    public bool Has(string key) =>
        TryGet(key, out var element) && element.ValueKind != JsonValueKind.Null;

    /// <summary>Tries to get the raw <see cref="JsonElement"/> at <paramref name="key"/>.</summary>
    public bool TryGet(string key, out JsonElement value)
    {
        if (_isObject && _root.TryGetProperty(key, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>Reads the value as a string, coercing JSON numbers and booleans to their textual form. Null when
    /// the key is absent or JSON null.</summary>
    public string? GetString(string key) =>
        TryGet(key, out var element) ? ReadString(element) : null;

    /// <summary>Reads the value as a <see cref="double"/>, or null when the key is absent or not a JSON number.</summary>
    public double? GetDouble(string key) =>
        TryGet(key, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var d)
            ? d
            : null;

    /// <summary>Reads the value as an <see cref="int"/>, rounding a fractional number to nearest. Null when the key
    /// is absent or not a JSON number.</summary>
    public int? GetInt(string key)
    {
        var d = GetDouble(key);
        return d.HasValue ? (int)Math.Round(d.Value, MidpointRounding.AwayFromZero) : null;
    }

    /// <summary>Reads an integer from a nested path <c>{outerKey}.{innerKey}</c>, as used by Z2M colour-channel
    /// objects. Null when either level is absent or not a JSON number.</summary>
    public int? TryGetNestedInt(string outerKey, string innerKey)
    {
        if (!TryGet(outerKey, out var outer) || outer.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!outer.TryGetProperty(innerKey, out var inner) || inner.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        return inner.TryGetDouble(out var d)
            ? (int)Math.Round(d, MidpointRounding.AwayFromZero)
            : null;
    }

    /// <summary>Maps the value to a canonical <see cref="bool"/> via <see cref="ToggleMap"/>. An unrecognised
    /// on/off form returns null rather than a silent guess.</summary>
    public bool? GetToggle(string key)
    {
        if (!TryGet(key, out var element))
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when element.TryGetDouble(out var d) => ToggleMap.ToBool(d),
            JsonValueKind.String => ToggleMap.TryToBool(element.GetString()),
            _ => null
        };
    }

    /// <summary>Maps the string value through <paramref name="map"/> to a canonical value. Null when the key is
    /// absent or the vendor value is not in the map.</summary>
    public TCanonical? GetMapped<TCanonical>(string key, ValueMap<TCanonical> map)
        where TCanonical : class
    {
        ArgumentNullException.ThrowIfNull(map);
        var raw = GetString(key);
        return raw is not null && map.TryMap(raw, out var canonical) ? canonical : null;
    }

    /// <summary>Runs the numeric value through <paramref name="converter"/>, a pure vendor-unit to canonical-unit
    /// conversion. Null when the key is absent or not a JSON number.</summary>
    public TResult? GetConverted<TResult>(string key, Func<double, TResult> converter)
        where TResult : struct
    {
        ArgumentNullException.ThrowIfNull(converter);
        var raw = GetDouble(key);
        return raw.HasValue ? converter(raw.Value) : null;
    }

    private static string? ReadString(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => null,
            _ => element.GetRawText()
        };

    /// <summary>A disposable owner of a parsed vendor payload, owning the backing <see cref="JsonDocument"/>.</summary>
    public sealed class Owned : IDisposable
    {
        private readonly JsonDocument _document;

        internal Owned(JsonDocument document)
        {
            _document = document;
            Payload = new VendorPayload(document.RootElement);
        }

        /// <summary>The parsed payload view.</summary>
        public VendorPayload Payload { get; }

        /// <summary>Disposes the backing <see cref="JsonDocument"/>.</summary>
        public void Dispose() => _document.Dispose();
    }
}
