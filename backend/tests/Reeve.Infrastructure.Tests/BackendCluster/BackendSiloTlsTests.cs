using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class BackendSiloTlsTests
{
    private readonly RecordingLoggerProvider logs = new();

    [Fact]
    public void A_refused_certificate_is_refused_and_logged_once_as_a_warning_naming_the_reason_and_the_subject()
    {
        var admitted = BackendSiloTls.Admit(
            new CertificateVerdict.Refused(CertificateRefusal.SubjectNotAllowed, "pool:garage"), logs.CreateLogger("tls"));

        admitted.Should().BeFalse();
        var entry = logs.Entries.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Warning);
        entry.Message.Should().Contain("SubjectNotAllowed").And.Contain("pool:garage");
    }

    [Fact]
    public void A_certificate_without_a_subject_is_logged_with_none()
    {
        BackendSiloTls.Admit(new CertificateVerdict.Refused(CertificateRefusal.NoCertificate, null), logs.CreateLogger("tls"))
            .Should().BeFalse();

        logs.Entries.Should().ContainSingle().Which.Message.Should().Contain("NoCertificate").And.Contain("none");
    }

    [Fact]
    public void An_accepted_certificate_is_admitted_without_a_log_entry()
    {
        BackendSiloTls.Admit(new CertificateVerdict.Accepted("backend-silo"), logs.CreateLogger("tls")).Should().BeTrue();

        logs.Entries.Should().BeEmpty();
    }
}
