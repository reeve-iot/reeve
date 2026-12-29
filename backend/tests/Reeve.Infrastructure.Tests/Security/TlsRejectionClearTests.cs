using System.Diagnostics;
using Reeve.Tests.Shared;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Egress;
using Reeve.Infrastructure.Security;
using Spin = Reeve.Infrastructure.Tests.Plugins.Spin;
using System.Net.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class TlsRejectionClearTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 0, 41, 55, TimeSpan.Zero);

    private readonly IAlertRegistry _alerts = Substitute.For<IAlertRegistry>();
    private readonly OpenTlsRejections _open = new();
    private readonly AlertTlsRejectionSink _sink;

    public TlsRejectionClearTests()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => Now);
        _alerts.RaiseAsync(default!, default, default).ReturnsForAnyArgs(Task.CompletedTask);
        _alerts.ClearAsync(default!, default, default, default).ReturnsForAnyArgs(true);
        _sink = new AlertTlsRejectionSink(_alerts, _open, clock, NullLogger<AlertTlsRejectionSink>.Instance);
    }

    private static TlsRejection Rejection(string issuer = "CN=ExampleCA Intermediate CA") =>
        new(issuer, SslPolicyErrors.RemoteCertificateChainErrors, ["NotTimeValid"], "CN=bao.example", Now.AddDays(-1), Now.AddSeconds(-24), "AB12");

    private static string FingerprintOf(string subsystem, string host, string issuer) =>
        AlertFingerprint.Create(AlertKindCatalog.All["tls.certificate_rejected"], new Dictionary<string, string?>
        {
            ["subsystem"] = subsystem,
            ["host"] = host,
            ["issuer"] = issuer,
        }).Hash;

    private async Task<int> DrainClearsAsync()
    {
        using var cancel = new CancellationTokenSource();
        var service = new TlsRejectionClearService(_open, _alerts, new FakeConfigView<OpenAlertState>(), NullLogger<TlsRejectionClearService>.Instance);
        var loop = service.ClearLoopAsync(cancel.Token);
        await Spin.UntilAsync(() => _open.Clears.Count == 0, TimeSpan.FromSeconds(30));
        await cancel.CancelAsync();
        await loop;
        return _alerts.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IAlertRegistry.ClearAsync));
    }

    [Fact]
    public void A_rejection_raises_the_alert_with_the_reason_in_its_text_and_metadata()
    {
        _sink.Report("secret-provider:home-bao", "bao.example", Rejection());

        _alerts.Received(1).RaiseAsync(Arg.Is<AlertRaiseRequest>(request =>
            request.Fingerprint.Kind == "tls.certificate_rejected"
            && request.Payload.Message.Contains("NotTimeValid", StringComparison.Ordinal)
            && request.Payload.Message.Contains("RemoteCertificateChainErrors", StringComparison.Ordinal)
            && request.Payload.MetadataJson!.Contains("AB12", StringComparison.Ordinal)
            && request.Payload.MetadataJson.Contains("CN=bao.example", StringComparison.Ordinal)),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
        _sink.HasOpenRejections.Should().BeTrue();
    }

    [Fact]
    public async Task A_later_accepted_handshake_to_the_same_host_clears_the_alert_it_raised()
    {
        _sink.Report("secret-provider:home-bao", "bao.example", Rejection());

        _sink.Accepted("secret-provider:home-bao", "BAO.example");

        (await DrainClearsAsync()).Should().Be(1);
        await _alerts.Received(1).ClearAsync(FingerprintOf("secret-provider:home-bao", "bao.example", "CN=ExampleCA Intermediate CA"),
            Now, Now, Arg.Any<CancellationToken>());
        _sink.HasOpenRejections.Should().BeFalse("nothing is open any more, so the next handshake does no work");
    }

    [Fact]
    public async Task An_accepted_handshake_clears_a_rejection_that_named_another_issuer()
    {
        _sink.Report("secret-provider:home-bao", "bao.example", Rejection("CN=Old Intermediate"));
        _sink.Report("secret-provider:home-bao", "bao.example", Rejection("CN=New Intermediate"));

        _sink.Accepted("secret-provider:home-bao", "bao.example");

        (await DrainClearsAsync()).Should().Be(2);
    }

    [Fact]
    public async Task An_accepted_handshake_to_another_host_or_by_another_subsystem_clears_nothing()
    {
        _sink.Report("secret-provider:home-bao", "bao.example", Rejection());

        _sink.Accepted("secret-provider:home-bao", "other.example");
        _sink.Accepted("core:webhook", "bao.example");

        (await DrainClearsAsync()).Should().Be(0);
        _sink.HasOpenRejections.Should().BeTrue();
    }

    [Fact]
    public async Task A_success_with_no_open_alert_makes_no_store_call_and_queues_nothing()
    {
        var reporter = new CertificateRejectionAlertReporter(_sink, NullLogger<CertificateRejectionAlertReporter>.Instance);
        var wrapped = reporter.Wrap("secret-provider:home-bao", (_, _, _, _) => true);

        wrapped(new HttpRequestMessage(HttpMethod.Get, "https://bao.example/"), null, null, SslPolicyErrors.None).Should().BeTrue();

        _open.Clears.Count.Should().Be(0);
        _alerts.ReceivedCalls().Should().BeEmpty();
        (await DrainClearsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task The_wrapped_callback_clears_the_open_alert_when_the_handshake_is_accepted_and_keeps_its_verdict()
    {
        _sink.Report("secret-provider:home-bao", "bao.example", Rejection());
        var reporter = new CertificateRejectionAlertReporter(_sink, NullLogger<CertificateRejectionAlertReporter>.Instance);

        reporter.Wrap("secret-provider:home-bao", (_, _, _, _) => true)(new HttpRequestMessage(HttpMethod.Get, "https://bao.example/"),
            null, null, SslPolicyErrors.None).Should().BeTrue();

        (await DrainClearsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_clear_the_store_refuses_is_retried_by_the_next_accepted_handshake()
    {
        _alerts.ClearAsync(default!, default, default, default).ReturnsForAnyArgs(false, true);
        _sink.Report("secret-provider:home-bao", "bao.example", Rejection());
        _sink.Accepted("secret-provider:home-bao", "bao.example");
        await DrainClearsAsync();
        _sink.HasOpenRejections.Should().BeTrue("the store saw a newer rejection, so the alert stays known");

        _sink.Accepted("secret-provider:home-bao", "bao.example");
        await DrainClearsAsync();

        _sink.HasOpenRejections.Should().BeFalse();
    }

    [Fact]
    public void A_refresh_drops_an_alert_cleared_elsewhere_and_learns_one_raised_by_another_replica()
    {
        var kept = FingerprintOf("s", "kept.example", "i");
        _open.MarkOpen("s", "gone.example", FingerprintOf("s", "gone.example", "i"));
        _open.MarkOpen("s", "kept.example", kept);

        _open.Replace([(new OpenTlsRejections.TlsKey("s", "kept.example"), kept),
            (new OpenTlsRejections.TlsKey("s", "remote.example"), "remote-fp")], Stopwatch.GetTimestamp());

        _open.Contains("s", "gone.example", FingerprintOf("s", "gone.example", "i")).Should().BeFalse();
        _open.Contains("s", "kept.example", kept).Should().BeTrue();
        _open.Contains("s", "remote.example", "remote-fp").Should().BeTrue();
    }

    [Fact]
    public void A_rejection_marked_after_a_refresh_began_survives_it_because_the_read_may_have_missed_it()
    {
        var readStartedAt = Stopwatch.GetTimestamp();
        _open.MarkOpen("s", "late.example", "late-fp");

        _open.Replace([], readStartedAt);

        _open.Contains("s", "late.example", "late-fp").Should().BeTrue();
    }

    [Fact]
    public void A_log_only_sink_never_reports_an_open_rejection_so_a_success_does_no_work()
    {
        var sink = new LoggedTlsRejectionSink(NullLogger<LoggedTlsRejectionSink>.Instance);

        sink.Report("s", "h.example", Rejection());

        sink.HasOpenRejections.Should().BeFalse();
    }

    [Fact]
    public void The_log_limiter_lets_one_rejection_per_host_through_each_interval()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var limiter = new TlsRejectionLogLimiter(time);

        limiter.ShouldLog("s", "a.example").Should().BeTrue();
        limiter.ShouldLog("s", "a.example").Should().BeFalse("the same host was just logged");
        limiter.ShouldLog("s", "b.example").Should().BeTrue("another host has its own interval");
        limiter.ShouldLog("other", "a.example").Should().BeTrue("so has another subsystem");
        time.Advance(TlsRejectionLogLimiter.Interval + TimeSpan.FromSeconds(1));
        limiter.ShouldLog("s", "a.example").Should().BeTrue("the interval has passed");
    }

    [Fact]
    public void The_log_limiter_keeps_a_host_still_inside_its_interval_when_a_full_table_is_swept()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var limiter = new TlsRejectionLogLimiter(time);
        for (var i = 0; i < 1023; i++) limiter.ShouldLog("s", $"h{i}.example").Should().BeTrue();
        time.Advance(TlsRejectionLogLimiter.Interval / 2);
        limiter.ShouldLog("s", "live.example").Should().BeTrue();
        time.Advance(TlsRejectionLogLimiter.Interval / 2 + TimeSpan.FromSeconds(1));

        limiter.ShouldLog("s", "fresh.example").Should().BeTrue();

        limiter.ShouldLog("s", "live.example").Should().BeFalse("it was logged within the interval and must survive the sweep");
        limiter.ShouldLog("s", "h0.example").Should().BeTrue("its interval had passed");
    }

    [Fact]
    public void A_sink_whose_open_check_throws_never_fails_the_handshake()
    {
        var sink = Substitute.For<ITlsRejectionSink>();
        sink.HasOpenRejections.Returns(_ => throw new InvalidOperationException("broken"));
        var wrapped = new CertificateRejectionAlertReporter(sink, NullLogger<CertificateRejectionAlertReporter>.Instance)
            .Wrap("s", (_, _, _, _) => true);

        var accepted = () => wrapped(new HttpRequestMessage(HttpMethod.Get, "https://a.example/"), null, null, SslPolicyErrors.None);

        accepted.Should().NotThrow().Subject.Should().BeTrue();
    }
}
