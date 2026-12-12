using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Reeve.Domain.Alerts;

public sealed class AlertFingerprint : IEquatable<AlertFingerprint>
{
    private AlertFingerprint(string kind, string canonical, string hash, IReadOnlyDictionary<string, string> parameters)
    {
        Kind = kind;
        Canonical = canonical;
        Hash = hash;
        Parameters = parameters;
    }

    public string Kind { get; }
    public string Canonical { get; }
    public string Hash { get; }
    public IReadOnlyDictionary<string, string> Parameters { get; }

    public Guid? PluginInstanceId =>
        Parameters.TryGetValue("pluginInstanceId", out var value) && TryParseGuid(value, out var id) ? id : null;

    public static AlertFingerprint Create(AlertKindDefinition kind, IReadOnlyDictionary<string, string?> parameters)
    {
        ValidateParameters(kind, parameters);
        var normalised = Normalise(kind, parameters);

        var canonical = string.Join('|', new[] { kind.Code }.Concat(normalised.Select(pair => $"{Encode(pair.Key)}={Encode(pair.Value)}")));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        var present = normalised.Where(pair => pair.Value.Length > 0).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        return new AlertFingerprint(kind.Code, canonical, hash, present);
    }

    private static void ValidateParameters(AlertKindDefinition kind, IReadOnlyDictionary<string, string?> parameters)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(parameters);
        if (!AlertKindCatalog.All.TryGetValue(kind.Code, out var registered) || !ReferenceEquals(registered, kind))
            throw new ArgumentException($"Alert kind '{kind.Code}' is not a catalogue entry.", nameof(kind));
        foreach (var key in parameters.Keys)
        {
            if (!kind.FingerprintParameters.Contains(key, StringComparer.Ordinal))
                throw new ArgumentException($"Parameter '{key}' is not part of alert kind '{kind.Code}'.", nameof(parameters));
        }
    }

    private static Dictionary<string, string> Normalise(AlertKindDefinition kind, IReadOnlyDictionary<string, string?> parameters)
    {
        var normalised = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in kind.FingerprintParameters.Order(StringComparer.Ordinal))
        {
            var raw = parameters.GetValueOrDefault(key);
            var optional = kind.OptionalFingerprintParameters.Contains(key, StringComparer.Ordinal);
            if (optional ? string.IsNullOrEmpty(raw) : string.IsNullOrWhiteSpace(raw))
            {
                if (!optional) throw new ArgumentException($"Required parameter '{key}' is missing for alert kind '{kind.Code}'.", nameof(parameters));
                normalised[key] = string.Empty;
                continue;
            }

            var value = NormaliseValue(key, raw);
            if (string.Equals(key, "pluginInstanceId", StringComparison.Ordinal) && !TryParseGuid(value, out _))
                throw new ArgumentException($"Parameter '{key}' of alert kind '{kind.Code}' must be a GUID.", nameof(parameters));
            normalised[key] = value;
        }

        return normalised;
    }

    public bool Equals(AlertFingerprint? other) => other is not null && string.Equals(Hash, other.Hash, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as AlertFingerprint);

    public override int GetHashCode() => Hash.GetHashCode(StringComparison.Ordinal);

    public override string ToString() => Canonical;

    private static string NormaliseValue(string key, string value)
    {
        if (TryParseGuid(value, out var id)) return id.ToString("D", CultureInfo.InvariantCulture);
        return string.Equals(key, "host", StringComparison.Ordinal) ? value.ToLowerInvariant() : value;
    }

    private static bool TryParseGuid(string value, out Guid id)
    {
        id = Guid.Empty;
        var hyphenated = value.Length == 36;
        if (!hyphenated && value.Length != 32) return false;
        for (var i = 0; i < value.Length; i++)
        {
            var separator = hyphenated && (i is 8 or 13 or 18 or 23);
            if (separator ? value[i] != '-' : !(value[i] is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F'))) return false;
        }

        return Guid.TryParseExact(value, hyphenated ? "D" : "N", out id);
    }

    private static string Encode(string value) => value.Replace("%", "%25", StringComparison.Ordinal)
        .Replace("|", "%7C", StringComparison.Ordinal);
}
