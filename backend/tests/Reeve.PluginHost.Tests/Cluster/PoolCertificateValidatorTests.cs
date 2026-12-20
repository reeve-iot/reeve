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
    public void A_leaf_is_refused_as_expired_when_the_validators_clock_is_past_its_end()
    {
        using var leaf = authority.Issue(PoolCertificateSubjects.ForPool("garage"), Current);
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(10));

        PoolCertificateValidator.ForSilo("garage", Current, authority.Certificate, clock).Validate(leaf)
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
}
