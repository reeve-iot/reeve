using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.PluginHost.Tests.Cluster;

internal sealed class TestAuthority : IDisposable
{
    private static readonly Oid[] BothUsages = [new("1.3.6.1.5.5.7.3.1"), new("1.3.6.1.5.5.7.3.2")];

    public TestAuthority()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=test-ca", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(30));
        Certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
    }

    public X509Certificate2 Certificate { get; }

    public X509Certificate2 Issue(string subject, string? tokenFingerprint) =>
        Create(subject, tokenFingerprint, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1), BothUsages);

    public X509Certificate2 IssueWithUsage(string subject, string? tokenFingerprint, Oid[] usage) =>
        Create(subject, tokenFingerprint, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1), usage);

    private X509Certificate2 Create(string subject, string? tokenFingerprint, DateTimeOffset notBefore, DateTimeOffset notAfter, Oid[] usage)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        if (usage.Length > 0)
        {
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(OidsOf(usage), false));
        }

        if (tokenFingerprint is not null)
        {
            var names = new SubjectAlternativeNameBuilder();
            names.AddUri(new Uri(PoolCertificateToken.UriOf(tokenFingerprint)));
            request.CertificateExtensions.Add(names.Build());
        }

        using var signed = request.Create(Certificate, notBefore, notAfter, RandomNumberGenerator.GetBytes(8));
        return X509CertificateLoader.LoadPkcs12(signed.CopyWithPrivateKey(key).Export(X509ContentType.Pkcs12), null);
    }

    private static OidCollection OidsOf(Oid[] usage)
    {
        var collection = new OidCollection();
        foreach (var oid in usage)
        {
            collection.Add(oid);
        }

        return collection;
    }

    public void Dispose() => Certificate.Dispose();
}
