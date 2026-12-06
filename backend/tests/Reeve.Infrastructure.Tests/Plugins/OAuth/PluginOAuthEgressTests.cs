using System.Collections.Concurrent;
using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Security;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

public sealed class PluginOAuthEgressTests
{
    private const string PluginTypeId = "acme-cloud";
    private const string TokenHost = "idp.example";
    private static readonly Guid PendingInstanceId = Guid.NewGuid();

    internal sealed class RecordingRecorder : IBlockedEgressRecorder
    {
        public ConcurrentQueue<BlockedEgressSignal> Signals { get; } = new();

        public void Record(BlockedEgressSignal signal) => Signals.Enqueue(signal);
    }

    internal static PluginOAuthEgress Egress(
        Func<string, IPAddress[]> resolve, TestAllowlist? allowlist = null, IBlockedEgressRecorder? recorder = null,
        bool lanOnlyThroughOwnerAddresses = false)
    {
        var provider = TestEgressAllowlistProvider.FromOptions(allowlist ?? new TestAllowlist());
        var guard = new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance,
            HostTlsTrust.None, CertificateRejectionAlertReporter.None, allowlistProvider: provider)
        {
            ResolveHost = (host, _) => Task.FromResult(resolve(host)),
        };
        using var services = new ServiceCollection().AddSingleton<IEgressAllowlistProvider>(provider).BuildServiceProvider();
        return ActivatorUtilities.CreateInstance<PluginOAuthEgress>(services, guard, Options.Create(new SsrfGuardOptions()),
            Options.Create(new PluginEgressOptions { LanOnlyThroughOwnerAddresses = lanOnlyThroughOwnerAddresses }),
            new OpenEgressAlerts(), recorder ?? new RecordingRecorder(), NullLoggerFactory.Instance);
    }

    internal static IPluginOAuthEgress AdmittingEveryTokenEndpoint()
    {
        var egress = Substitute.For<IPluginOAuthEgress>();
        egress.AdmitsTokenEndpoint(default!, default!).ReturnsForAnyArgs(true);
        return egress;
    }

    private static Task<HttpResponseMessage> ExchangeAsync(PluginOAuthEgress egress, string url, params string[] grantedHosts)
    {
        var client = egress.CreateTokenClient(PluginTypeId, PendingInstanceId, grantedHosts);
        return client.PostAsync(url, new FormUrlEncodedContent([new("grant_type", "authorization_code")]))
            .ContinueWith(task => { client.Dispose(); return task; }).Unwrap();
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("fd00:ec2::254", false)]
    [InlineData("fd20:ce::254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("192.168.1.20", true)]
    [InlineData("fd12:3456::20", true)]
    public async Task A_token_endpoint_resolving_to_a_closed_address_is_refused_at_connect_and_recorded_against_the_plugin_type(
        string address, bool lanOnlyThroughOwnerAddresses)
    {
        var recorder = new RecordingRecorder();
        var egress = Egress(_ => [IPAddress.Parse(address)], recorder: recorder,
            lanOnlyThroughOwnerAddresses: lanOnlyThroughOwnerAddresses);

        var exchange = () => ExchangeAsync(egress, $"https://{TokenHost}/token", TokenHost);

        (await exchange.Should().ThrowAsync<HttpRequestException>()).WithInnerException<SsrfBlockedException>()
            .Which.Reason.Should().Be(SsrfBlockReason.BlockedPrivateIp);
        recorder.Signals.Should().ContainSingle().Which.Should().Match<BlockedEgressSignal>(signal =>
            signal.PluginTypeId == PluginTypeId && signal.PluginInstanceId == null
            && signal.Reason == nameof(SsrfBlockReason.BlockedPrivateIp)
            && signal.ResolvedIp == IPAddress.Parse(address).ToString());
    }

    [Fact]
    public async Task A_token_endpoint_outside_the_plugin_grant_is_refused_before_resolution_and_recorded()
    {
        var recorder = new RecordingRecorder();
        var resolved = 0;
        var egress = Egress(_ => { Interlocked.Increment(ref resolved); return [IPAddress.Loopback]; }, recorder: recorder);

        var exchange = () => ExchangeAsync(egress, $"https://{TokenHost}/token", "other.example");

        await exchange.Should().ThrowAsync<PluginEgressNotAllowedException>();
        resolved.Should().Be(0);
        recorder.Signals.Should().ContainSingle().Which.Reason.Should().Be(PluginHttpCallSink.PluginHostNotAllowlistedReason);
    }

    [Fact]
    public async Task A_token_endpoint_on_an_admitted_address_is_reached()
    {
        using var server = new LoopbackHttpResponder("""{"access_token":"a"}""");
        var recorder = new RecordingRecorder();
        var egress = Egress(_ => [IPAddress.Loopback],
            new TestAllowlist { AllowedAddresses = { IPAddress.Loopback } }, recorder);

        using var response = await ExchangeAsync(egress, $"http://{TokenHost}:{server.Port}/token", TokenHost);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        recorder.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_name_that_rebinds_to_a_metadata_address_after_an_admitted_answer_is_refused_at_the_next_connect()
    {
        using var server = new LoopbackHttpResponder("""{"access_token":"a"}""");
        var answers = new Queue<IPAddress>([IPAddress.Loopback, IPAddress.Parse("169.254.169.254")]);
        var recorder = new RecordingRecorder();
        var egress = Egress(_ => [answers.Dequeue()],
            new TestAllowlist { AllowedAddresses = { IPAddress.Loopback } }, recorder);
        var url = $"http://{TokenHost}:{server.Port}/token";

        using (var first = await ExchangeAsync(egress, url, TokenHost))
            first.StatusCode.Should().Be(HttpStatusCode.OK);
        var second = () => ExchangeAsync(egress, url, TokenHost);

        (await second.Should().ThrowAsync<HttpRequestException>()).WithInnerException<SsrfBlockedException>()
            .Which.ResolvedIp.Should().Be(IPAddress.Parse("169.254.169.254"));
        recorder.Signals.Should().ContainSingle();
    }

    [Theory]
    [InlineData("idp.example", "https://idp.example/token", true)]
    [InlineData("*.example", "https://idp.example/token", true)]
    [InlineData("*", "https://idp.example/token", true)]
    [InlineData("idp.example:8443", "https://idp.example/token", false)]
    [InlineData("other.example", "https://idp.example/token", false)]
    [InlineData("", "https://idp.example/token", false)]
    public void The_token_endpoint_is_admitted_only_by_the_plugin_grant(string granted, string endpoint, bool admitted)
    {
        var egress = Egress(_ => []);

        egress.AdmitsTokenEndpoint(granted.Length == 0 ? [] : [granted], new Uri(endpoint)).Should().Be(admitted);
    }

    [Theory]
    [InlineData("other.example", false)]
    [InlineData(TokenHost, true)]
    public void An_operator_host_or_private_host_entry_does_not_admit_a_token_endpoint_the_grant_lacks(string granted, bool admitted)
    {
        var egress = Egress(_ => [], new TestAllowlist { AllowedHosts = { TokenHost }, AllowedPrivateHosts = { TokenHost } });

        egress.AdmitsTokenEndpoint([granted], new Uri($"https://{TokenHost}/token")).Should().Be(admitted);
    }
}
