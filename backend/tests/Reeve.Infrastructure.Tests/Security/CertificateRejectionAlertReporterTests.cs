using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Egress;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class CertificateRejectionAlertReporterTests
{
    private static CertificateRejectionAlertReporter Reporter(ITlsRejectionSink sink) =>
        new(sink, NullLogger<CertificateRejectionAlertReporter>.Instance);

    private static TlsRejection Rejection(string issuer) =>
        new(issuer, SslPolicyErrors.RemoteCertificateChainErrors, [], null, null, null, null);

    [Fact]
    public async Task A_refusal_on_a_real_handshake_is_reported_under_the_host_the_stream_dialled()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        var sink = Substitute.For<ITlsRejectionSink>();

        var accepted = await server.ConnectAsync("localhost", Reporter(sink).Wrap("secret-provider:vault", (_, _, _, _) => false));

        accepted.Should().BeFalse("the wrapped verdict is unchanged");
        sink.Received(1).Report("secret-provider:vault", "localhost", Arg.Is<TlsRejection>(rejection => rejection.Issuer.Contains("Reeve test CA", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task An_accepted_certificate_is_not_reported()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        var sink = Substitute.For<ITlsRejectionSink>();

        (await server.ConnectAsync("localhost", Reporter(sink).Wrap("x", (_, _, _, _) => true))).Should().BeTrue();

        sink.DidNotReceiveWithAnyArgs().Report(default!, default!, default!);
    }

    [Fact]
    public void A_request_sender_is_named_by_its_normalised_host()
    {
        var sink = Substitute.For<ITlsRejectionSink>();
        var wrapped = Reporter(sink).Wrap("webhook", (_, _, _, _) => false);

        wrapped(new HttpRequestMessage(HttpMethod.Get, "https://Bücher.Example/x"), null, null, SslPolicyErrors.RemoteCertificateChainErrors)
            .Should().BeFalse();

        sink.Received(1).Report("webhook", "xn--bcher-kva.example", Arg.Is<TlsRejection>(rejection => rejection.Issuer == "unknown"));
    }

    [Fact]
    public void An_unrecognised_sender_is_reported_as_unknown_not_dropped()
    {
        var sink = Substitute.For<ITlsRejectionSink>();

        Reporter(sink).Wrap("webhook", (_, _, _, _) => false)(new object(), null, null, SslPolicyErrors.RemoteCertificateNameMismatch);

        sink.Received(1).Report("webhook", "unknown", Arg.Is<TlsRejection>(rejection => rejection.PolicyErrors == SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    [Fact]
    public void A_failing_sink_and_the_default_client_name_leave_the_verdict_alone()
    {
        var sink = Substitute.For<ITlsRejectionSink>();
        sink.When(s => s.Report(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TlsRejection>())).Do(_ => throw new InvalidOperationException("store down"));
        var wrapped = Reporter(sink).Wrap(string.Empty, (_, _, _, _) => false);

        var act = () => wrapped(new HttpRequestMessage(HttpMethod.Get, "https://a.example/"), null, null, SslPolicyErrors.None);

        act.Should().NotThrow().Subject.Should().BeFalse();
        sink.Received(1).Report("http-client", "a.example", Arg.Any<TlsRejection>());
    }

    [Fact]
    public void The_alert_sink_raises_a_tls_event_naming_subsystem_host_and_issuer()
    {
        var alerts = Substitute.For<IAlertRegistry>();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);

        new AlertTlsRejectionSink(alerts, new OpenTlsRejections(), clock, NullLogger<AlertTlsRejectionSink>.Instance)
            .Report("secret-provider:vault", "vault.example", Rejection("CN=Corp CA"));

        alerts.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request =>
            request.Fingerprint.Kind == "tls.certificate_rejected"
            && request.Fingerprint.Parameters["subsystem"] == "secret-provider:vault"
            && request.Fingerprint.Parameters["host"] == "vault.example"
            && request.Fingerprint.Parameters["issuer"] == "CN=Corp CA"
            && request.Payload.Message.Contains("vault.example", StringComparison.Ordinal)
            && request.Payload.Message.Contains("RemoteCertificateChainErrors", StringComparison.Ordinal)),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_alert_sink_does_not_wait_for_a_stuck_raise()
    {
        var alerts = Substitute.For<IAlertRegistry>();
        alerts.RaiseAsync(Arg.Any<AlertRaiseRequest>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new TaskCompletionSource().Task);
        var sink = new AlertTlsRejectionSink(alerts, new OpenTlsRejections(), Substitute.For<ISystemClock>(), NullLogger<AlertTlsRejectionSink>.Instance);

        var reported = Task.Run(() => sink.Report("s", "h.example", Rejection("i")));

        (await Task.WhenAny(reported, Task.Delay(TimeSpan.FromSeconds(5)))).Should().BeSameAs(reported);
    }

    [Fact]
    public async Task A_refusal_of_an_expired_leaf_records_the_policy_errors_the_chain_flags_and_the_presented_leaf()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer(expired: true);
        await using var server = new LoopbackTlsServer(leaf);
        var sink = Substitute.For<ITlsRejectionSink>();
        TlsRejection? seen = null;
        sink.When(s => s.Report(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TlsRejection>())).Do(call => seen = call.Arg<TlsRejection>());

        await server.ConnectAsync("localhost", Reporter(sink).Wrap("secret-provider:vault", (_, _, _, _) => false));

        seen.Should().NotBeNull();
        seen!.PolicyErrors.Should().HaveFlag(SslPolicyErrors.RemoteCertificateChainErrors);
        seen.ChainStatus.Should().Contain("NotTimeValid");
        seen.Subject.Should().Contain("CN=localhost");
        seen.NotAfter.Should().BeBefore(DateTimeOffset.UtcNow);
        seen.ThumbprintSha256.Should().Be(leaf.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256));
        seen.Reason.Should().Contain("NotTimeValid").And.Contain("RemoteCertificateChainErrors");
        seen.MetadataJson().Should().Contain(seen.ThumbprintSha256!);
    }

    [Fact]
    public async Task A_refusal_names_only_what_stands_against_the_chain_once_the_listed_roots_were_tried()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer(expired: true);
        await using var server = new LoopbackTlsServer(leaf);
        var sink = Substitute.For<ITlsRejectionSink>();
        TlsRejection? seen = null;
        sink.When(s => s.Report(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TlsRejection>())).Do(call => seen = call.Arg<TlsRejection>());
        var trust = HostTlsTrust.FromRoots(ca.AsCollection());

        await server.ConnectAsync("localhost", Reporter(sink).Wrap("secret-provider:vault", trust.ValidationCallback));

        seen.Should().NotBeNull();
        seen!.ChainStatus.Should().Equal("NotTimeValid");
        seen.Reason.Should().NotContain("PartialChain");
    }

    [Fact]
    public async Task A_refusal_keeps_the_untrusted_root_when_no_roots_are_listed()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        var sink = Substitute.For<ITlsRejectionSink>();
        TlsRejection? seen = null;
        sink.When(s => s.Report(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TlsRejection>())).Do(call => seen = call.Arg<TlsRejection>());

        await server.ConnectAsync("localhost", Reporter(sink).Wrap("secret-provider:vault", HostTlsTrust.None.ValidationCallback));

        seen.Should().NotBeNull();
        seen!.ChainStatus.Should().Contain(status => status == "PartialChain" || status == "UntrustedRoot");
    }

    [Fact]
    public void A_name_mismatch_the_roots_cannot_help_adds_no_chain_status_the_platform_did_not_report()
    {
        using var platformCa = new TestCa();
        using var otherCa = new TestCa("Other test CA");
        using var leaf = platformCa.IssueServer("other.example");
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(platformCa.AsCollection());
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.Build(leaf).Should().BeTrue("the platform found nothing wrong with the chain");

        HostTlsTrust.FromRoots(otherCa.AsCollection()).IsTrusted(leaf, chain, SslPolicyErrors.RemoteCertificateNameMismatch).Should().BeFalse();

        TlsRejection.Capture(leaf, chain, SslPolicyErrors.RemoteCertificateNameMismatch).ChainStatus.Should().BeEmpty();
    }
}
