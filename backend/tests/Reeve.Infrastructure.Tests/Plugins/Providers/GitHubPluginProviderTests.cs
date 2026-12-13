using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;

namespace Reeve.Infrastructure.Tests.Plugins.Providers;

public sealed class GitHubPluginProviderTests
{
    private const string RealGitHubReleaseJson = """
    [
      {
        "tag_name": "v1.4.2",
        "name": "Release 1.4.2",
        "draft": false,
        "prerelease": false,
        "created_at": "2026-01-02T09:15:00Z",
        "published_at": "2026-01-02T10:30:00Z",
        "assets": [
          {
            "name": "reeve-plugin.json",
            "size": 512,
            "url": "https://api.github.com/repos/acme/reeve-plugin-foo/releases/assets/101",
            "browser_download_url": "https://github.com/acme/reeve-plugin-foo/releases/download/v1.4.2/reeve-plugin.json"
          },
          {
            "name": "Acme.Foo.dll",
            "size": 204800,
            "url": "https://api.github.com/repos/acme/reeve-plugin-foo/releases/assets/102",
            "browser_download_url": "https://github.com/acme/reeve-plugin-foo/releases/download/v1.4.2/Acme.Foo.dll"
          }
        ]
      }
    ]
    """;

    private static GitHubPluginProvider CreateProvider(string responseJson, HttpStatusCode status = HttpStatusCode.OK)
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(responseJson, System.Text.Encoding.UTF8, "application/json"),
        });

        var client = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/") };
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("github").Returns(client);

        var options = Options.Create(new PluginsOptions { MaxReleasesPerRepo = 50 });
        return new GitHubPluginProvider(factory, options, NullLogger<GitHubPluginProvider>.Instance);
    }

    [Fact]
    public async Task Deserializes_real_github_snake_case_release()
    {
        var provider = CreateProvider(RealGitHubReleaseJson);

        var releases = await provider.ListReleasesAsync("acme/reeve-plugin-foo", token: null, CancellationToken.None);

        releases.Should().ContainSingle("the snake_case release must deserialize");
        var release = releases[0];
        release.Version.Should().Be("1.4.2", "tag_name must bind (v-prefix trimmed)");
        release.ReleasedAtUtc.Should().Be(new DateTimeOffset(2026, 1, 2, 10, 30, 0, TimeSpan.Zero),
            "published_at must bind, not created_at nor UtcNow");
        release.ManifestAssetUrl.Should().Be(
            "https://api.github.com/repos/acme/reeve-plugin-foo/releases/assets/101",
            "the asset is downloaded through the API, which serves a private repository's assets to its credential");
    }

    [Fact]
    public async Task Resolves_the_dll_asset_to_its_api_download_url()
    {
        var provider = CreateProvider(RealGitHubReleaseJson);

        await provider.ListReleasesAsync("acme/reeve-plugin-foo", token: null, CancellationToken.None);
        var dllUrl = provider.ResolveAssetUrl("acme/reeve-plugin-foo", "1.4.2", "Acme.Foo.dll");

        dllUrl.Should().Be("https://api.github.com/repos/acme/reeve-plugin-foo/releases/assets/102");
    }

    [Theory]
    [InlineData("https://api.github.com/repos/acme/reeve-plugin-foo/releases/assets/101", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/1/reeve-plugin.json", false)]
    public async Task The_repository_credential_goes_to_the_release_list_and_only_to_github_credential_hosts(string manifestUrl, bool presented)
    {
        var seen = new List<(Uri Url, string? Bearer)>();
        var handler = new StubHttpMessageHandler(request =>
        {
            seen.Add((request.RequestUri!, request.Headers.Authorization?.Parameter));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(RealGitHubReleaseJson, System.Text.Encoding.UTF8, "application/json"),
            };
        });
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("github").Returns(_ => new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/") });
        var provider = new GitHubPluginProvider(factory, Options.Create(new PluginsOptions { MaxReleasesPerRepo = 50 }),
            NullLogger<GitHubPluginProvider>.Instance);

        await provider.ListReleasesAsync("acme/private-plugin", new Reeve.Application.Repositories.RepositoryToken("https://github.com/acme/private-plugin", "ghp_repo_token"), CancellationToken.None);
        await provider.DownloadManifestAsync(manifestUrl, new Reeve.Application.Repositories.RepositoryToken("https://github.com/acme/private-plugin", "ghp_repo_token"), CancellationToken.None);

        seen[0].Should().Be((new Uri("https://api.github.com/repos/acme/private-plugin/releases?per_page=30"), "ghp_repo_token"));
        seen[1].Bearer.Should().Be(presented ? "ghp_repo_token" : null);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
