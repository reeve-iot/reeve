using System.Text.Json;
using System.Text.RegularExpressions;

namespace Reeve.Infrastructure.Authentication;

public static class WebAuthnOriginPolicy
{
    public const string AndroidScheme = "android:";

    public const string AndroidOriginPrefix = "android:apk-key-hash:";

    private static readonly Regex AndroidOriginPattern = new(
        @"^android:apk-key-hash:[A-Za-z0-9_-]{43}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex CertificateFingerprintPattern = new(
        @"^([0-9A-F]{2}:){31}[0-9A-F]{2}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex BareCertificateFingerprintPattern = new(
        @"^([0-9A-Fa-f]{2}:){31}[0-9A-Fa-f]{2}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string[] Normalize(IEnumerable<string>? configuredOrigins)
    {
        if (configuredOrigins is null)
        {
            return [];
        }

        return configuredOrigins
            .Where(origin => !string.IsNullOrWhiteSpace(origin))
            .Select(origin => origin.Trim())
            .ToArray();
    }

    public static bool IsAndroidOrigin(string origin) =>
        origin.StartsWith(AndroidScheme, StringComparison.Ordinal);

    public static bool IsWellFormedAndroidOrigin(string origin) =>
        AndroidOriginPattern.IsMatch(origin);

    public static IReadOnlyList<string> FindMalformedAndroidOrigins(IEnumerable<string>? configuredOrigins) =>
        Normalize(configuredOrigins)
            .Where(origin => IsAndroidOrigin(origin) && !IsWellFormedAndroidOrigin(origin))
            .ToArray();

    public static bool IsCertificateFingerprint(string origin) =>
        BareCertificateFingerprintPattern.IsMatch(origin);

    public static IReadOnlyList<string> FindBareCertificateFingerprints(IEnumerable<string>? configuredOrigins) =>
        Normalize(configuredOrigins)
            .Where(IsCertificateFingerprint)
            .ToArray();

    public static string? TryReadOrigin(byte[]? clientDataJson)
    {
        if (clientDataJson is null || clientDataJson.Length == 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(clientDataJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return document.RootElement.TryGetProperty("origin", out var origin)
                && origin.ValueKind == JsonValueKind.String
                    ? origin.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string AndroidOriginFromCertificateFingerprint(string colonSeparatedHexSha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(colonSeparatedHexSha256);

        if (!CertificateFingerprintPattern.IsMatch(colonSeparatedHexSha256))
        {
            throw new ArgumentException(
                $"'{colonSeparatedHexSha256}' is not a SHA-256 certificate fingerprint. Expected 32 "
                + "UPPERCASE hex byte pairs separated by colons (95 characters), the form "
                + "frontend/public/.well-known/assetlinks.json carries.",
                nameof(colonSeparatedHexSha256));
        }

        var digest = Convert.FromHexString(colonSeparatedHexSha256.Replace(":", string.Empty, StringComparison.Ordinal));

        var hash = Convert.ToBase64String(digest).Replace('+', '-').Replace('/', '_').TrimEnd('=');

        return AndroidOriginPrefix + hash;
    }

    public static string[] BuildEffectiveOrigins(
        IEnumerable<string>? configuredOrigins,
        string? rpId,
        bool trustOfficialAndroidApp)
    {
        var configured = Normalize(configuredOrigins);

        if (string.IsNullOrWhiteSpace(rpId))
        {
            return configured;
        }

        var effective = new List<string>(configured);

        if (configured.All(IsAndroidOrigin))
        {
            effective.Add("https://" + rpId.Trim());
        }

        if (trustOfficialAndroidApp)
        {
            effective.Add(ReeveAndroidApp.ReleaseOrigin);
        }

        return effective.Distinct(StringComparer.Ordinal).ToArray();
    }
}
