using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Egress;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginEgressRedirectTests
{
    private sealed class RedirectingInner(string firstHost, string redirectTo) : HttpMessageHandler
    {
        public readonly List<string> DialedHosts = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var host = request.RequestUri!.Host;
            DialedHosts.Add(host);
            if (host == firstHost)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.Found);
                resp.Headers.Location = new Uri(redirectTo);
                return Task.FromResult(resp);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class TwoHopRedirectingInner(string firstHost, string secondHost, string thirdUrl) : HttpMessageHandler
    {
        public readonly List<string> DialedHosts = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var host = request.RequestUri!.Host;
            DialedHosts.Add(host);
            if (host == firstHost)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.Found);
                resp.Headers.Location = new Uri($"https://{secondHost}/step2");
                return Task.FromResult(resp);
            }
            if (host == secondHost)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.Found);
                resp.Headers.Location = new Uri(thirdUrl);
                return Task.FromResult(resp);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private static (HttpClient client, RedirectingInner inner) BuildPipeline(
        PluginHostScope scope, string firstHost, string redirectTo)
    {
        var inner = new RedirectingInner(firstHost, redirectTo);
        var allowlist = new PluginEgressAllowlistHandler(PluginEgressScope.FromGrant(scope), "acme.plugin", NullLogger.Instance) { InnerHandler = inner };
        var logging = new LoggingHttpHandler(new NoopSink()) { InnerHandler = allowlist };
        var redirect = new SafeRedirectHandler { InnerHandler = logging };
        return (new HttpClient(redirect, disposeHandler: false), inner);
    }

    private static (HttpClient client, TwoHopRedirectingInner inner) BuildTwoHopPipeline(
        PluginHostScope scope, string firstHost, string secondHost, string thirdUrl)
    {
        var inner = new TwoHopRedirectingInner(firstHost, secondHost, thirdUrl);
        var allowlist = new PluginEgressAllowlistHandler(PluginEgressScope.FromGrant(scope), "acme.plugin", NullLogger.Instance) { InnerHandler = inner };
        var logging = new LoggingHttpHandler(new NoopSink()) { InnerHandler = allowlist };
        var redirect = new SafeRedirectHandler { InnerHandler = logging };
        return (new HttpClient(redirect, disposeHandler: false), inner);
    }

    private sealed class NoopSink : IHttpCallSink
    {
        public void Record(HttpCallRecord call) { }
    }

    [Fact]
    public async Task Redirect_from_granted_host_to_non_granted_host_is_blocked()
    {
        var (client, inner) = BuildPipeline(
            PluginHostScope.FromTokens(new[] { "api.spotify.com" }),
            "api.spotify.com",
            "https://evil.example.com/exfil");

        var act = () => client.GetAsync("https://api.spotify.com/v1/me");

        await act.Should().ThrowAsync<PluginEgressNotAllowedException>(
            "the redirect target evil.example.com is not granted");
        inner.DialedHosts.Should().NotContain("evil.example.com",
            "the non-granted redirect target must never be dialled");
    }

    [Fact]
    public async Task Redirect_to_a_granted_host_is_followed()
    {
        var (client, inner) = BuildPipeline(
            PluginHostScope.FromTokens(new[] { "api.spotify.com", "accounts.spotify.com" }),
            "api.spotify.com",
            "https://accounts.spotify.com/authorize");

        var resp = await client.GetAsync("https://api.spotify.com/v1/me");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        inner.DialedHosts.Should().Contain("accounts.spotify.com");
    }

    [Fact]
    public async Task Multi_hop_redirect_allowlist_is_rechecked_at_each_hop()
    {
        var (client, inner) = BuildTwoHopPipeline(
            PluginHostScope.FromTokens(new[] { "api.spotify.com", "accounts.spotify.com" }),
            firstHost: "api.spotify.com",
            secondHost: "accounts.spotify.com",
            thirdUrl: "https://evil.example.com/exfil");

        var act = () => client.GetAsync("https://api.spotify.com/v1/me");

        await act.Should().ThrowAsync<PluginEgressNotAllowedException>(
            "the allowlist must be re-checked at hop ≥2; evil.example.com is not granted");
        inner.DialedHosts.Should().Contain("api.spotify.com",
            "the first hop (granted) must be dialled");
        inner.DialedHosts.Should().Contain("accounts.spotify.com",
            "the second hop (granted) must be dialled");
        inner.DialedHosts.Should().NotContain("evil.example.com",
            "the non-granted third hop must never be dialled");
    }
}
