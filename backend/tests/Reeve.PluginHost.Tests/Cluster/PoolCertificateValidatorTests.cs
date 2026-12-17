using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class PoolCertificateValidatorTests : IDisposable
{
    private const string Current = "0123456789abcdef";

    private const string Older = "fedcba9876543210";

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
        var validator = PoolCertificateValidator.ForSilo("garage", Current, authority.Certificate);

        validator.Validate(authority.Issue(PoolCertificateSubjects.ForPool("garage"), Current)).Should().Be(new CertificateVerdict.Accepted("pool:garage"));
        validator.Validate(authority.Issue(PoolCertificateSubjects.Backend, null)).Should().Be(new CertificateVerdict.Accepted("backend"));
    }

    [Fact]
    public void The_silo_of_a_pool_refuses_the_certificate_of_another_pool()
    {
        var validator = PoolCertificateValidator.ForSilo("garage", Current, authority.Certificate);

        validator.Validate(authority.Issue(PoolCertificateSubjects.ForPool("orchard"), Current))
            .Should().Be(new CertificateVerdict.Refused(CertificateRefusal.SubjectNotAllowed, "pool:orchard"));
    }

    [Fact]
    public void The_backend_client_accepts_only_the_certificate_of_the_pool_it_dialled()
    {
        var validator = PoolCertificateValidator.ForBackendClient("garage", Current, authority.Certificate);

        validator.IsAccepted(authority.Issue(PoolCertificateSubjects.ForPool("garage"), Current)).Should().BeTrue();
        validator.IsAccepted(authority.Issue(PoolCertificateSubjects.ForPool("orchard"), Current)).Should().BeFalse();
        validator.IsAccepted(authority.Issue(PoolCertificateSubjects.Backend, null)).Should().BeFalse();
    }

    [Fact]
    public void A_certificate_of_another_authority_is_refused_whatever_its_subject()
    {
        var validator = PoolCertificateValidator.ForSilo("garage", Current, authority.Certificate);

        validator.Validate(otherAuthority.Issue(PoolCertificateSubjects.ForPool("garage"), Current))
            .Should().Be(new CertificateVerdict.Refused(CertificateRefusal.NotIssuedByTheCa, "pool:garage"));
    }

    [Fact]
    public void A_leaf_of_an_older_token_is_refused_by_both_validators()
    {
        using var older = authority.Issue(PoolCertificateSubjects.ForPool("garage"), Older);
        var stale = new CertificateVerdict.Refused(CertificateRefusal.StaleToken, "pool:garage");

        PoolCertificateValidator.ForSilo("garage", Current, authority.Certificate).Validate(older).Should().Be(stale);
        PoolCertificateValidator.ForBackendClient("garage", Current, authority.Certificate).Validate(older).Should().Be(stale);
    }

    [Fact]
    public void A_pool_leaf_without_a_token_fingerprint_is_refused_as_stale()
    {
        using var unbound = authority.Issue(PoolCertificateSubjects.ForPool("garage"), null);

        PoolCertificateValidator.ForSilo("garage", Current, authority.Certificate).Validate(unbound)
            .Should().Be(new CertificateVerdict.Refused(CertificateRefusal.StaleToken, "pool:garage"));
    }

    [Fact]
    public void The_backend_certificate_carries_no_token_and_a_token_does_not_decide_it()
    {
        using var backend = authority.Issue(PoolCertificateSubjects.Backend, null);

        PoolCertificateValidator.ForSilo("garage", Older, authority.Certificate).IsAccepted(backend).Should().BeTrue();
    }

    [Fact]
    public void An_expired_leaf_is_refused_as_expired()
    {
        using var expired = authority.Issue(PoolCertificateSubjects.ForPool("garage"), Current, DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddDays(-2));

        PoolCertificateValidator.ForSilo("garage", Current, authority.Certificate).Validate(expired)
            .Should().Be(new CertificateVerdict.Refused(CertificateRefusal.Expired, "pool:garage"));
    }

    [Fact]
    public void A_leaf_that_may_not_serve_both_ends_of_a_connection_is_refused()
    {
        using var serverOnly = authority.IssueWithUsage(PoolCertificateSubjects.ForPool("garage"), Current, [new Oid("1.3.6.1.5.5.7.3.1")]);
        using var noUsage = authority.IssueWithUsage(PoolCertificateSubjects.ForPool("garage"), Current, []);

        var validator = PoolCertificateValidator.ForSilo("garage", Current, authority.Certificate);

        validator.Validate(serverOnly).Should().Be(new CertificateVerdict.Refused(CertificateRefusal.WrongUsage, "pool:garage"));
        validator.Validate(noUsage).Should().Be(new CertificateVerdict.Refused(CertificateRefusal.WrongUsage, "pool:garage"));
    }

    [Fact]
    public void A_certificate_that_is_not_presented_is_refused()
    {
        PoolCertificateValidator.ForSilo("garage", Current, authority.Certificate).Validate(null)
            .Should().Be(new CertificateVerdict.Refused(CertificateRefusal.NoCertificate, null));
    }

    [Fact]
    public void A_pool_certificate_cannot_issue_a_backend_certificate_that_the_silo_would_accept()
    {
        using var pool = authority.Issue(PoolCertificateSubjects.ForPool("garage"), Current);
        using var poolKey = pool.GetECDsaPrivateKey()!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=backend", key, HashAlgorithmName.SHA256);
        var generator = X509SignatureGenerator.CreateForECDsa(poolKey);
        using var signed = request.Create(pool.SubjectName, generator, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(8));
        using var forged = signed.CopyWithPrivateKey(key);

        PoolCertificateValidator.ForSilo("garage", Current, authority.Certificate).IsAccepted(forged).Should().BeFalse();
    }

    private sealed class TestAuthority : IDisposable
    {
        private static readonly Oid[] BothUsages = [new("1.3.6.1.5.5.7.3.1"), new("1.3.6.1.5.5.7.3.2")];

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

        public X509Certificate2 Issue(string subject, string? tokenFingerprint) =>
            Create(subject, tokenFingerprint, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1), BothUsages);

        public X509Certificate2 Issue(string subject, string? tokenFingerprint, DateTimeOffset notBefore, DateTimeOffset notAfter) =>
            Create(subject, tokenFingerprint, notBefore, notAfter, BothUsages);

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
}
