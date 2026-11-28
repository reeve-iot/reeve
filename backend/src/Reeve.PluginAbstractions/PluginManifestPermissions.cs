namespace Reeve.PluginAbstractions;

/// <summary>Parsed, validated manifest permission request. Empty DeviceTypeNames ≡ all types, but
/// empty Hosts ≡ DENY-ALL egress — a deliberate inversion of the two sentinels.</summary>
public sealed record PluginManifestPermissions(
    IReadOnlyList<string> Codes,
    IReadOnlyList<string> RequiredCodes,
    IReadOnlyList<string> DeviceTypeNames,
    IReadOnlyList<string> Hosts)
{
    /// <summary>The baseline-only request: no codes, no device-type restriction (≡ all types), no egress hosts.</summary>
    public static readonly PluginManifestPermissions Empty =
        new(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
}
