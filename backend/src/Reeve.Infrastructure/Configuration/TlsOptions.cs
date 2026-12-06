using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed partial class TlsOptions
{
    public const string SectionName = "Tls";
    public const int MaximumBytes = 64 * 1024;

    public string? TrustedCaCertificates { get; set; }

    [GeneratedRegex("-----END CERTIFICATE-----\\s*-----BEGIN CERTIFICATE-----", RegexOptions.CultureInvariant)]
    private static partial Regex AdjacentCertificateBlocks { get; }

    [GeneratedRegex("-----BEGIN CERTIFICATE-----([\\s\\S]*?)-----END CERTIFICATE-----", RegexOptions.CultureInvariant)]
    private static partial Regex CertificateBlock { get; }

    [GeneratedRegex("\\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace { get; }

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var expanded = value.Replace("\\n", "\n", StringComparison.Ordinal);
        var compact = AdjacentCertificateBlocks.Replace(expanded, "-----END CERTIFICATE-----\n-----BEGIN CERTIFICATE-----");
        var matches = CertificateBlock.Matches(compact);
        if (matches.Count == 0)
        {
            throw InvalidBundle(1, "no PEM certificate block was found");
        }

        var residue = CertificateBlock.Replace(compact, string.Empty);
        if (!string.IsNullOrWhiteSpace(residue))
        {
            throw InvalidBundle(matches.Count + 1, "text appears outside a PEM certificate block");
        }

        var normalized = new List<string>(matches.Count);
        for (var index = 0; index < matches.Count; index++)
        {
            try
            {
                var base64 = Whitespace.Replace(matches[index].Groups[1].Value, string.Empty);
                using var certificate = X509Certificate2.CreateFromPem("-----BEGIN CERTIFICATE-----\n" + base64 + "\n-----END CERTIFICATE-----");
                normalized.Add(certificate.ExportCertificatePem());
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException or FormatException)
            {
                throw InvalidBundle(index + 1, "certificate is not valid X.509 PEM");
            }
        }

        var delivered = string.Join('\n', normalized).Replace("\n", "\\n", StringComparison.Ordinal);
        if (Encoding.UTF8.GetByteCount(delivered) > MaximumBytes)
        {
            throw new InvalidOperationException("Tls__TrustedCaCertificates exceeds the 64 KiB limit after normalization.");
        }

        return delivered;
    }

    public static X509Certificate2Collection LoadCertificates(string? value)
    {
        var certificates = new X509Certificate2Collection();
        var delivered = Normalize(value);
        if (delivered.Length > 0)
        {
            certificates.ImportFromPem(delivered.Replace("\\n", "\n", StringComparison.Ordinal));
        }

        return certificates;
    }

    private static InvalidOperationException InvalidBundle(int index, string reason)
        => new($"Tls__TrustedCaCertificates block {index} is invalid: {reason}.");
}

public sealed class TlsOptionsValidator : IValidateOptions<TlsOptions>
{
    public ValidateOptionsResult Validate(string? name, TlsOptions options)
    {
        try
        {
            _ = TlsOptions.Normalize(options.TrustedCaCertificates);
            return ValidateOptionsResult.Success;
        }
        catch (InvalidOperationException ex)
        {
            return ValidateOptionsResult.Fail(ex.Message);
        }
    }
}
