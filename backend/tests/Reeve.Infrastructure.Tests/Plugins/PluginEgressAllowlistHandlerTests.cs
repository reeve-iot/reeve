using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginEgressAllowlistHandlerTests
{
    private sealed class RecordingInner : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)); }
    }

    private static (HttpClient client, RecordingInner inner) Build(PluginHostScope scope)
    {
        var inner = new RecordingInner();
        var handler = new PluginEgressAllowlistHandler(PluginEgressScope.FromGrant(scope), "acme.plugin", NullLogger.Instance)
        { InnerHandler = inner };
        return (new HttpClient(handler), inner);
    }

    [Fact]
    public async Task Granted_host_passes_through()
    {
        var (client, inner) = Build(PluginHostScope.FromTokens(new[] { "api.spotify.com", "*.spotify.com" }));
        (await client.GetAsync("https://api.spotify.com/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        inner.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Wildcard_token_matches_a_subdomain()
    {
        var (client, inner) = Build(PluginHostScope.FromTokens(new[] { "*.spotify.com" }));
        await client.GetAsync("https://accounts.spotify.com/api/token");
        inner.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Non_granted_host_throws_and_never_dials()
    {
        var (client, inner) = Build(PluginHostScope.FromTokens(new[] { "api.spotify.com" }));
        var act = () => client.GetAsync("https://evil.example.com/steal");
        (await act.Should().ThrowAsync<PluginEgressNotAllowedException>()).Which.Host.Should().Be("evil.example.com");
        inner.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Deny_all_scope_rejects_every_host()
    {
        var (client, inner) = Build(PluginHostScope.DenyAll);
        await ((Func<Task>)(() => client.GetAsync("https://api.spotify.com/v1/me"))).Should().ThrowAsync<PluginEgressNotAllowedException>();
        inner.Calls.Should().Be(0);
    }

    [Fact]
    public async Task AllowAnyHost_passes_any_host()
    {
        var (client, inner) = Build(PluginHostScope.FromTokens(new[] { "*" }));
        await client.GetAsync("https://anything.example.org/x");
        await client.GetAsync("https://other.example.net/y");
        inner.Calls.Should().Be(2);
    }

    [Fact]
    public async Task Port_constrained_token_rejects_mismatched_port()
    {
        var (client, inner) = Build(PluginHostScope.FromTokens(new[] { "api.example.com:8443" }));
        await ((Func<Task>)(() => client.GetAsync("https://api.example.com/x"))).Should().ThrowAsync<PluginEgressNotAllowedException>();
        inner.Calls.Should().Be(0);
    }
}
