using AwesomeAssertions;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class BackendSiloCertificateValidatorTests : IDisposable
{
    private const string Token = "0123456789abcdef";

    private readonly TestAuthority authority = new();

    private readonly TestAuthority otherAuthority = new();

    public void Dispose()
    {
        authority.Dispose();
        otherAuthority.Dispose();
    }

    [Fact]
    public void The_backend_silo_accepts_a_certificate_of_the_backend_silo_subject_and_no_token_decides_it()
    {
        using var silo = authority.Issue(PoolCertificateSubjects.BackendSilo, null);

        PoolCertificateValidator.ForBackendSilo(authority.Certificate).Validate(silo)
            .Should().Be(new CertificateVerdict.Accepted("backend-silo"));
    }

    [Fact]
    public void The_backend_silo_refuses_the_backend_client_certificate_and_the_certificate_of_a_pool()
    {
        using var backend = authority.Issue(PoolCertificateSubjects.Backend, null);
        using var pool = authority.Issue(PoolCertificateSubjects.ForPool("garage"), Token);
        var validator = PoolCertificateValidator.ForBackendSilo(authority.Certificate);

        validator.Validate(backend).Should().Be(new CertificateVerdict.Refused(CertificateRefusal.SubjectNotAllowed, "backend"));
        validator.Validate(pool).Should().Be(new CertificateVerdict.Refused(CertificateRefusal.SubjectNotAllowed, "pool:garage"));
    }

    [Fact]
    public void The_silo_of_a_pool_and_the_clients_of_a_pool_refuse_the_backend_silo_certificate()
    {
        using var silo = authority.Issue(PoolCertificateSubjects.BackendSilo, null);

        PoolCertificateValidator.ForSilo("garage", Token, authority.Certificate).Validate(silo)
            .Should().Be(new CertificateVerdict.Refused(CertificateRefusal.SubjectNotAllowed, "backend-silo"));
        PoolCertificateValidator.ForBackendClient("garage", Token, authority.Certificate).Validate(silo)
            .Should().Be(new CertificateVerdict.Refused(CertificateRefusal.SubjectNotAllowed, "backend-silo"));
    }

    [Fact]
    public void The_backend_silo_refuses_a_certificate_another_authority_issued_and_a_missing_certificate()
    {
        using var foreign = otherAuthority.Issue(PoolCertificateSubjects.BackendSilo, null);
        var validator = PoolCertificateValidator.ForBackendSilo(authority.Certificate);

        validator.Validate(foreign).Should().Be(new CertificateVerdict.Refused(CertificateRefusal.NotIssuedByTheCa, "backend-silo"));
        validator.Validate(null).Should().Be(new CertificateVerdict.Refused(CertificateRefusal.NoCertificate, null));
    }
}
