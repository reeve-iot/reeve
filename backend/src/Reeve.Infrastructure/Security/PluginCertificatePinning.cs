using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Security;

internal static class PluginCertificatePinning
{
    public static bool TryGetPin(
        IReadOnlyDictionary<string, PluginTrustedCertificate>? pins,
        string host,
        out PluginTrustedCertificate pin)
    {
        pin = default!;
        if (pins is null || pins.Count == 0 || string.IsNullOrEmpty(host))
        {
            return false;
        }

        foreach (var entry in pins)
        {
            if (string.Equals(entry.Key, host, StringComparison.OrdinalIgnoreCase))
            {
                pin = entry.Value;
                return true;
            }
        }

        return false;
    }

    public static bool ShouldAccept(
        string host,
        X509Certificate2? certificate,
        SslPolicyErrors policyErrors,
        IReadOnlyDictionary<string, PluginTrustedCertificate>? pins)
    {
        if (TryGetPin(pins, host, out var pin))
        {
            return certificate is not null && MatchesPin(certificate, pin);
        }

        return policyErrors == SslPolicyErrors.None;
    }

    public static bool MatchesPin(X509Certificate2 certificate, PluginTrustedCertificate pin)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(pin);

        var actual = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        foreach (var thumbprint in pin.Sha256Thumbprints)
        {
            if (string.Equals(Normalize(thumbprint), actual, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string Normalize(string thumbprint)
        => thumbprint.Replace(":", "").Replace("-", "").Replace(" ", "").Trim();
}
