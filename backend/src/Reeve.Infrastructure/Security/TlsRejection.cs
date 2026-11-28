using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Reeve.Infrastructure.Security;

public sealed record TlsRejection(
    string Issuer,
    SslPolicyErrors PolicyErrors,
    IReadOnlyList<string> ChainStatus,
    string? Subject,
    DateTimeOffset? NotBefore,
    DateTimeOffset? NotAfter,
    string? ThumbprintSha256)
{
    private const int MaxReasonLength = 400;

    public static TlsRejection Capture(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        var issuer = string.IsNullOrWhiteSpace(certificate?.Issuer) ? "unknown" : certificate.Issuer;
        string? subject = null, thumbprint = null;
        DateTimeOffset? notBefore = null, notAfter = null;
        if (certificate is not null)
        {
            try
            {
                using var owned = certificate is X509Certificate2 ? null : X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                var leaf = certificate as X509Certificate2 ?? owned!;
                subject = leaf.Subject;
                notBefore = new DateTimeOffset(leaf.NotBefore.ToUniversalTime(), TimeSpan.Zero);
                notAfter = new DateTimeOffset(leaf.NotAfter.ToUniversalTime(), TimeSpan.Zero);
                thumbprint = leaf.GetCertHashString(HashAlgorithmName.SHA256);
            }
            catch (CryptographicException)
            {
            }
        }

        return new TlsRejection(issuer, errors, ChainFlags(chain), subject, notBefore, notAfter, thumbprint);
    }

    public string Reason
    {
        get
        {
            var reason = PolicyErrors.ToString();
            if (ChainStatus.Count > 0) reason += $" [{string.Join(", ", ChainStatus)}]";
            if (NotBefore is { } from && NotAfter is { } to)
                reason += $"; the presented certificate is valid from {Utc(from)} to {Utc(to)}";
            return reason.Length <= MaxReasonLength ? reason : reason[..MaxReasonLength];
        }
    }

    public string MetadataJson() => JsonSerializer.Serialize(new
    {
        policyErrors = PolicyErrors.ToString(),
        chainStatus = ChainStatus,
        subject = Subject,
        issuer = Issuer,
        notBefore = NotBefore,
        notAfter = NotAfter,
        thumbprintSha256 = ThumbprintSha256,
    });

    private static string Utc(DateTimeOffset time) => time.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    internal static string[] StatusNames(IEnumerable<X509ChainStatus> statuses)
    {
        var flags = statuses.Aggregate(X509ChainStatusFlags.NoError, (all, status) => all | status.Status);
        return flags == X509ChainStatusFlags.NoError
            ? []
            : flags.ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    private static IReadOnlyList<string> ChainFlags(X509Chain? chain)
    {
        if (chain is null) return [];
        try
        {
            return HostTlsTrust.RefusedStatus(chain) ?? StatusNames(chain.ChainStatus);
        }
        catch (ObjectDisposedException)
        {
            return [];
        }
    }
}
