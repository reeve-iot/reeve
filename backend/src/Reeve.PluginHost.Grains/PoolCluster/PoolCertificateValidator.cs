using System.Collections.Frozen;
using System.Security.Cryptography.X509Certificates;

namespace Reeve.PluginHost.Grains.PoolCluster;

public sealed class PoolCertificateValidator
{
    private readonly X509Certificate2 ca;
    private readonly FrozenSet<string> allowedSubjects;

    private PoolCertificateValidator(X509Certificate2 ca, IEnumerable<string> allowedSubjects)
    {
        ArgumentNullException.ThrowIfNull(ca);
        this.ca = ca;
        this.allowedSubjects = allowedSubjects.ToFrozenSet(StringComparer.Ordinal);
    }

    public static PoolCertificateValidator ForSilo(string poolId, X509Certificate2 ca) =>
        new(ca, [PoolCertificateSubjects.ForPool(poolId), PoolCertificateSubjects.Backend]);

    public static PoolCertificateValidator ForBackendClient(string poolId, X509Certificate2 ca) =>
        new(ca, [PoolCertificateSubjects.ForPool(poolId)]);

    public CertificateVerdict Validate(X509Certificate2? certificate)
    {
        if (certificate is null)
        {
            return new CertificateVerdict.Refused(CertificateRefusal.NoCertificate, null);
        }

        var subject = certificate.GetNameInfo(X509NameType.SimpleName, false);
        if (!IsIssuedByCa(certificate))
        {
            return new CertificateVerdict.Refused(CertificateRefusal.NotIssuedByTheCa, subject);
        }

        return allowedSubjects.Contains(subject)
            ? new CertificateVerdict.Accepted(subject)
            : new CertificateVerdict.Refused(CertificateRefusal.SubjectNotAllowed, subject);
    }

    public bool IsAccepted(X509Certificate2? certificate) => Validate(certificate) is CertificateVerdict.Accepted;

    private bool IsIssuedByCa(X509Certificate2 certificate)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(certificate)
            && chain.ChainElements.Count == 2
            && chain.ChainElements[1].Certificate.Thumbprint == ca.Thumbprint;
    }
}
