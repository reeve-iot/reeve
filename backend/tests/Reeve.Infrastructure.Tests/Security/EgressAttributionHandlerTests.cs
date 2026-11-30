using System.Net;
using AwesomeAssertions;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class EgressAttributionHandlerTests
{
    private sealed class FakeRecorder : IBlockedEgressRecorder
    {
        public readonly List<BlockedEgressSignal> Signals = new();
        public void Record(BlockedEgressSignal signal) => Signals.Add(signal);
    }

    private sealed class ThrowingHandler(SsrfBlockedException ex) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw ex;
    }

    [Fact]
    public async Task Records_one_signal_with_tag_and_exception_fields_then_rethrows()
    {
        var recorder = new FakeRecorder();
        var ex = new SsrfBlockedException(SsrfBlockReason.BlockedPrivateIp, "10.0.0.5", 8080,
            IPAddress.Parse("10.0.0.5"), "connect-time block");
        var client = new HttpClient(
            new EgressAttributionHandler("core:webhook", recorder, new OpenEgressAlerts()) { InnerHandler = new ThrowingHandler(ex) });

        var act = () => client.GetAsync("https://blocked.example.com/hook");
        await act.Should().ThrowAsync<SsrfBlockedException>();

        var signal = recorder.Signals.Should().ContainSingle().Subject;
        signal.Subsystem.Should().Be("core:webhook");
        signal.Reason.Should().Be(nameof(SsrfBlockReason.BlockedPrivateIp));
        signal.Host.Should().Be("10.0.0.5");
        signal.Port.Should().Be(8080);
        signal.ResolvedIp.Should().Be("10.0.0.5");
        signal.Scheme.Should().Be("https");
    }

    [Fact]
    public async Task A_block_at_connect_time_through_the_real_guard_is_recorded()
    {
        var recorder = new FakeRecorder();
        var guard = new SsrfGuard(Microsoft.Extensions.Options.Options.Create(new SsrfGuardOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None);
        var client = new HttpClient(new EgressAttributionHandler("core:oci", recorder, new OpenEgressAlerts())
        {
            InnerHandler = guard.CreateGuardedHandler(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)),
        });

        await ((Func<Task>)(() => client.GetAsync("http://127.0.0.1:9/v2/"))).Should().ThrowAsync<HttpRequestException>();

        var signal = recorder.Signals.Should().ContainSingle().Subject;
        signal.Subsystem.Should().Be("core:oci");
        signal.Reason.Should().Be(nameof(SsrfBlockReason.BlockedPrivateIp));
        signal.ResolvedIp.Should().Be("127.0.0.1");
    }

    [Fact]
    public async Task Non_ssrf_faults_pass_through_without_recording()
    {
        var recorder = new FakeRecorder();
        var client = new HttpClient(new EgressAttributionHandler("core:webhook", recorder, new OpenEgressAlerts())
            { InnerHandler = new ThrowingHandler2() });

        await ((Func<Task>)(() => client.GetAsync("https://x/y"))).Should().ThrowAsync<HttpRequestException>();
        recorder.Signals.Should().BeEmpty();
    }

    private static BlockedEgressSignal Denial(string subsystem, string host, int port, Guid? instance = null) =>
        new(host, port, "https", null, "HostNotAllowlisted", subsystem, null, instance, null, null);

    private static AlertFingerprint Raised(BlockedEgressSignal signal) => EgressAlertFingerprint.TryCreate(signal)!;

    private static HttpClient Client(string subsystem, OpenEgressAlerts open) =>
        new(new EgressAttributionHandler(subsystem, new FakeRecorder(), open) { InnerHandler = new RespondingHandler() });

    [Fact]
    public async Task An_allowed_call_queues_the_clear_of_the_alert_the_denial_raised()
    {
        var open = new OpenEgressAlerts();
        var denial = Raised(Denial("core:webhook", "blocked.example.com", 443));
        open.MarkOpen(denial);

        (await Client("core:webhook", open).GetAsync("https://blocked.example.com/hook")).StatusCode.Should().Be(HttpStatusCode.OK);

        open.Clears.TryRead(out var queued).Should().BeTrue();
        queued.Fingerprint.Should().Be(denial.Hash);
        open.Contains(denial).Should().BeFalse("a queued clear is not queued twice");
    }

    [Theory]
    [InlineData("core:oci", "blocked.example.com", 443)]
    [InlineData("core:webhook", "other.example.com", 443)]
    [InlineData("core:webhook", "blocked.example.com", 8443)]
    public async Task A_call_to_another_subject_host_or_port_clears_nothing(string subsystem, string host, int port)
    {
        var open = new OpenEgressAlerts();
        var denial = Raised(Denial("core:webhook", "blocked.example.com", 443));
        open.MarkOpen(denial);

        await Client(subsystem, open).GetAsync($"https://{host}:{port}/hook");

        open.Clears.TryRead(out _).Should().BeFalse();
        open.Contains(denial).Should().BeTrue();
    }

    [Fact]
    public async Task A_denial_on_the_punycode_host_is_cleared_by_a_call_that_names_the_unicode_host()
    {
        var open = new OpenEgressAlerts();
        var denial = Raised(Denial("core:webhook", "xn--bcher-kva.example", 443));
        open.MarkOpen(denial);

        await Client("core:webhook", open).GetAsync("https://bücher.example/hook");

        open.Clears.TryRead(out var queued).Should().BeTrue();
        queued.Fingerprint.Should().Be(denial.Hash);
    }

    [Fact]
    public void A_denial_of_one_plugin_instance_is_not_cleared_by_the_call_of_another()
    {
        var open = new OpenEgressAlerts();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var denialA = Raised(Denial("plugin", "blocked.example.com", 443, a));
        open.MarkOpen(denialA);

        open.CallAllowed("plugin", b, "blocked.example.com", 443);
        open.Clears.TryRead(out _).Should().BeFalse();

        open.CallAllowed("plugin", a, "blocked.example.com", 443);
        open.Clears.TryRead(out var queued).Should().BeTrue();
        queued.Fingerprint.Should().Be(denialA.Hash);
        Raised(Denial("plugin", "blocked.example.com", 443, b)).Should().NotBe(denialA);
    }

    [Fact]
    public async Task A_stuck_clear_never_delays_or_fails_the_response()
    {
        var open = new OpenEgressAlerts();
        open.MarkOpen(Raised(Denial("core:webhook", "blocked.example.com", 443)));
        var client = Client("core:webhook", open);
        client.Timeout = TimeSpan.FromSeconds(1);

        (await client.GetAsync("https://blocked.example.com/hook")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private sealed class ThrowingHandler2 : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new HttpRequestException("refused");
    }

    private sealed class RespondingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
}
