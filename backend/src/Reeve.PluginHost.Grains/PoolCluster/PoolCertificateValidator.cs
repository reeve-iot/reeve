using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Reeve.PluginHost.Grains.PoolCluster;

public sealed class PoolCertificateValidator
{
    private static readonly Oid ServerAuthentication = new("1.3.6.1.5.5.7.3.1");

    private static readonly Oid ClientAuthentication = new("1.3.6.1.5.5.7.3.2");

    private readonly X509Certificate2 ca;
    private readonly TimeProvider clock;
    private readonly FrozenDictionary<string, string?> expectedTokenBySubject;

    private PoolCertificateValidator(X509Certificate2 ca, IReadOnlyDictionary<string, string?> expectedTokenBySubject, TimeProvider? clock)
    {
        ArgumentNullException.ThrowIfNull(ca);
        this.ca = ca;
        this.clock = clock ?? TimeProvider.System;
        this.expectedTokenBySubject = expectedTokenBySubject.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public static PoolCertificateValidator ForSilo(string poolId, string tokenFingerprint, X509Certificate2 ca, TimeProvider? clock = null) =>
        new(ca, new Dictionary<string, string?>
        {
            [PoolCertificateSubjects.ForPool(poolId)] = tokenFingerprint,
            [PoolCertificateSubjects.Backend] = null,
        },
        clock);

    public static PoolCertificateValidator ForBackendClient(string poolId, string tokenFingerprint, X509Certificate2 ca, TimeProvider? clock = null) =>
        new(ca, new Dictionary<string, string?> { [PoolCertificateSubjects.ForPool(poolId)] = tokenFingerprint }, clock);

    public static PoolCertificateValidator ForBackendSilo(X509Certificate2 ca, TimeProvider? clock = null) =>
        new(ca, new Dictionary<string, string?> { [PoolCertificateSubjects.BackendSilo] = null }, clock);

    public CertificateVerdict Validate(X509Certificate2? certificate)
    {
        if (certificate is null)
        {
            return new CertificateVerdict.Refused(CertificateRefusal.NoCertificate, null);
        }

        var subject = certificate.GetNameInfo(X509NameType.SimpleName, false);
        return Chain(certificate) switch
        {
            ChainResult.Untrusted => new CertificateVerdict.Refused(CertificateRefusal.NotIssuedByTheCa, subject),
            ChainResult.Expired => new CertificateVerdict.Refused(CertificateRefusal.Expired, subject),
            ChainResult.Trusted when !HasLeafUsage(certificate) => new CertificateVerdict.Refused(CertificateRefusal.WrongUsage, subject),
            ChainResult.Trusted => Judge(certificate, subject),
            _ => throw new InvalidOperationException("The chain result is not a known case."),
        };
    }

    public bool IsAccepted(X509Certificate2? certificate) => Validate(certificate) is CertificateVerdict.Accepted;

    private CertificateVerdict Judge(X509Certificate2 certificate, string subject) =>
        expectedTokenBySubject.TryGetValue(subject, out var expectedToken)
            ? expectedToken is null || expectedToken == PoolCertificateToken.Of(certificate)
                ? new CertificateVerdict.Accepted(subject)
                : new CertificateVerdict.Refused(CertificateRefusal.StaleToken, subject)
            : new CertificateVerdict.Refused(CertificateRefusal.SubjectNotAllowed, subject);

    private ChainResult Chain(X509Certificate2 certificate)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationTime = clock.GetUtcNow().UtcDateTime;
        var built = chain.Build(certificate);
        var endsAtCa = chain.ChainElements.Count == 2 && chain.ChainElements[1].Certificate.Thumbprint == ca.Thumbprint;
        return built switch
        {
            true when endsAtCa => ChainResult.Trusted,
            false when endsAtCa && chain.ChainStatus.All(status => status.Status == X509ChainStatusFlags.NotTimeValid) => ChainResult.Expired,
            _ => ChainResult.Untrusted,
        };
    }

    private static bool HasLeafUsage(X509Certificate2 certificate)
    {
        var constraints = certificate.Extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault();
        var usage = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault();
        var oids = usage?.EnhancedKeyUsages.Cast<Oid>().Select(oid => oid.Value).ToHashSet() ?? [];
        return constraints is { CertificateAuthority: false }
            && oids.Contains(ServerAuthentication.Value)
            && oids.Contains(ClientAuthentication.Value);
    }

    private enum ChainResult
    {
        Trusted,
        Untrusted,
        Expired,
    }
}
