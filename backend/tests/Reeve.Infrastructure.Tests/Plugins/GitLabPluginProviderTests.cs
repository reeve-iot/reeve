using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class GitLabPluginProviderTests
{
    private sealed class RouteHandler(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(route(request));
        }
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private static GitLabPluginProvider Build(RouteHandler handler, out RepositoryHostPolicy policy)
    {
        policy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["gitlab.example.com"] }));
        var options = Options.Create(new PluginsOptions { MaxReleasesPerRepo = 30 });
        return new GitLabPluginProvider(new SingleClientFactory(new HttpClient(handler)), policy, options, NullLogger<GitLabPluginProvider>.Instance);
    }

    private const string ReleasesJson = """
    [
      {"tag_name":"v1.2.0","released_at":"2026-05-01T00:00:00Z","assets":{"links":[
        {"name":"reeve-plugin.json","url":"https://gitlab.example.com/g/p/-/releases/v1.2.0/downloads/reeve-plugin.json","direct_asset_url":"https://gitlab.example.com/g/p/dl/manifest"},
        {"name":"Acme.Plugin.dll","url":"https://gitlab.example.com/g/p/-/releases/v1.2.0/downloads/Acme.Plugin.dll"}
      ]}}
    ]
    """;

    [Fact]
    public async Task Lists_releases_and_sends_private_token()
    {
        var handler = new RouteHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(ReleasesJson) });
        var provider = Build(handler, out _);

        var releases = await provider.ListReleasesAsync("gitlab.example.com/g/p", new Reeve.Application.Repositories.RepositoryToken("https://gitlab.example.com/g/p", "glpat-xyz"), CancellationToken.None);

        releases.Should().ContainSingle();
        releases[0].Version.Should().Be("1.2.0");
        releases[0].ManifestAssetUrl.Should().Contain("dl/manifest");
        handler.Requests.Should().ContainSingle()
            .Which.Headers.GetValues("PRIVATE-TOKEN").Should().ContainSingle().Which.Should().Be("glpat-xyz");
        provider.ResolveAssetUrl("gitlab.example.com/g/p", "1.2.0", "Acme.Plugin.dll").Should().Contain("Acme.Plugin.dll");
    }

    [Fact]
    public async Task Rejects_slug_whose_host_is_not_allowlisted()
    {
        var handler = new RouteHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("[]") });
        var provider = Build(handler, out _);

        var act = () => provider.ListReleasesAsync("evil.example.org/g/p", null, CancellationToken.None);
        await act.Should().ThrowAsync<PluginInstallFailedException>().Where(e => e.Reason == "untrusted_host");
    }

    [Fact]
    public void IsAllowedHost_follows_the_host_policy()
    {
        var provider = Build(new RouteHandler(_ => new HttpResponseMessage()), out _);
        provider.IsAllowedHost("https://gitlab.example.com/g/p/dl").Should().BeTrue();
        provider.IsAllowedHost("https://attacker.test/x").Should().BeFalse();
    }

    private sealed class UnboundedContent(long size) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            var buffer = new byte[8192];
            long written = 0;
            while (written < size)
            {
                var n = (int)Math.Min(buffer.Length, size - written);
                await stream.WriteAsync(buffer.AsMemory(0, n));
                written += n;
            }
        }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    [Fact]
    public async Task DownloadManifest_rejects_oversized_body_without_content_length()
    {
        var handler = new RouteHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new UnboundedContent(1_048_576 + 4096),
        });
        var provider = Build(handler, out _);

        var act = () => provider.DownloadManifestAsync("https://gitlab.example.com/g/p/manifest", new Reeve.Application.Repositories.RepositoryToken("https://gitlab.example.com/g/p", "glpat"), CancellationToken.None);

        await act.Should().ThrowAsync<PluginInstallFailedException>().Where(e => e.Reason == "manifest_too_large");
    }
}
