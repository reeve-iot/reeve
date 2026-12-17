using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class PoolCertificateValidatorTests : IDisposable
{
    private readonly TestAuthority authority = new();

    private readonly TestAuthority otherAuthority = new();

    public void Dispose()
    {
        authority.Dispose();
        otherAuthority.Dispose();
    }

    [Fact]
    public void The_silo_of_a_pool_accepts_the_certificate_of_its_own_pool_and_the_backend()
    {
        var validator = PoolCertificateValidator.ForSilo("garage", authority.Certificate);

        validator.Validate(authority.Issue(PoolCertificateSubjects.ForPool("garage"))).Should().Be(new CertificateVerdict.Accepted("pool:garage"));
        validator.Validate(authority.Issue(PoolCertificateSubjects.Backend)).Should().Be(new CertificateVerdict.Accepted("backend"));
    }

    [Fact]
    public void The_silo_of_a_pool_refuses_the_certificate_of_another_pool()
    {
        var validator = PoolCertificateValidator.ForSilo("garage", authority.Certificate);

        validator.Validate(authority.Issue(PoolCertificateSubjects.ForPool("orchard")))
            .Should().Be(new CertificateVerdict.Refused(CertificateRefusal.SubjectNotAllowed, "pool:orchard"));
    }

    [Fact]
    public void The_backend_client_accepts_only_the_certificate_of_the_pool_it_dialled()
    {
        var validator = PoolCertificateValidator.ForBackendClient("garage", authority.Certificate);

        validator.IsAccepted(authority.Issue(PoolCertificateSubjects.ForPool("garage"))).Should().BeTrue();
        validator.IsAccepted(authority.Issue(PoolCertificateSubjects.ForPool("orchard"))).Should().BeFalse();
        validator.IsAccepted(authority.Issue(PoolCertificateSubjects.Backend)).Should().BeFalse();
    }

    [Fact]
    public void A_certificate_of_another_authority_is_refused_whatever_its_subject()
    {
        var validator = PoolCertificateValidator.ForSilo("garage", authority.Certificate);

        validator.Validate(otherAuthority.Issue(PoolCertificateSubjects.ForPool("garage")))
            .Should().Be(new CertificateVerdict.Refused(CertificateRefusal.NotIssuedByTheCa, "pool:garage"));
    }

    [Fact]
    public void A_certificate_that_is_not_presented_is_refused()
    {
        PoolCertificateValidator.ForSilo("garage", authority.Certificate).Validate(null)
            .Should().Be(new CertificateVerdict.Refused(CertificateRefusal.NoCertificate, null));
    }

    [Fact]
    public void A_pool_certificate_cannot_issue_a_backend_certificate_that_the_silo_would_accept()
    {
        using var pool = authority.Issue(PoolCertificateSubjects.ForPool("garage"));
        using var poolKey = pool.GetECDsaPrivateKey()!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=backend", key, HashAlgorithmName.SHA256);
        var generator = X509SignatureGenerator.CreateForECDsa(poolKey);
        using var signed = request.Create(pool.SubjectName, generator, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(8));
        using var forged = signed.CopyWithPrivateKey(key);

        PoolCertificateValidator.ForSilo("garage", authority.Certificate).IsAccepted(forged).Should().BeFalse();
    }

    private sealed class TestAuthority : IDisposable
    {
        public TestAuthority()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=test-ca", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
            Certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
        }

        public X509Certificate2 Certificate { get; }

        public X509Certificate2 Issue(string subject)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=" + subject, key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            using var signed = request.Create(Certificate, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(8));
            return X509CertificateLoader.LoadPkcs12(signed.CopyWithPrivateKey(key).Export(X509ContentType.Pkcs12), null);
        }

        public void Dispose() => Certificate.Dispose();
    }
}
