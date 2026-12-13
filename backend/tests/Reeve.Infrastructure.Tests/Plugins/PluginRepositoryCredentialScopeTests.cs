using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryCredentialScopeTests : IDisposable
{
    private const string Token = "test-pat-plugin-0123456789";

    private sealed class FixedClock : ISystemClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    private sealed class RouteHandler(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(route(request));
        }
    }

    private sealed class BaseAddressFactory(HttpMessageHandler handler, Uri baseAddress) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = baseAddress };
    }

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    public void Dispose() => db.Dispose();

    private RepositoryCredentialStore Store() => new(
        db, new FixedClock(), Substitute.For<IAuditWriter>(), new EphemeralDataProtectionProvider(), new KnownSecretRegistry(),
        Substitute.For<IFeatureConfig<IndexesConfig>>(), DeploymentCapabilities.All);

    private async Task<(PluginRepository Repo, RepositoryCredentialStore Store)> RepositoryAsync(
        PluginRepositoryProvider provider, string slug, string credentialHost)
    {
        var store = Store();
        var credential = await store.CreateAsync(Guid.NewGuid(), credentialHost, "label", Token);
        return (new PluginRepository(Guid.NewGuid(), slug, slug, null, true, provider, Guid.NewGuid(), DateTimeOffset.UnixEpoch, credential.Id), store);
    }

    [Theory]
    [InlineData("github.com", true)]
    [InlineData("api.github.com", true)]
    [InlineData("gitlab.com", false)]
    [InlineData("github.com.evil.test", false)]
    public async Task A_github_plugin_repository_sends_its_token_to_the_release_api_only_inside_its_scope(string credentialHost, bool sent)
    {
        var (repo, store) = await RepositoryAsync(PluginRepositoryProvider.GitHub, "acme/plugin", credentialHost);
        var handler = new RouteHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") });
        var provider = new GitHubPluginProvider(
            new BaseAddressFactory(handler, new Uri("https://api.github.com/")),
            Options.Create(new PluginsOptions()), NullLogger<GitHubPluginProvider>.Instance);

        var grant = await PluginArtifactDownloader.GrantAsync(store, repo, CancellationToken.None);
        await provider.ListReleasesAsync(repo.Slug, grant.Token, CancellationToken.None);

        handler.Requests.Should().ContainSingle().Which.Headers.Authorization?.Parameter.Should().Be(sent ? Token : null);
        (grant.Withheld?.Destination == "https://github.com").Should().Be(!sent);
    }

    [Theory]
    [InlineData("registry.example.com", true)]
    [InlineData("https://registry.example.com/", true)]
    [InlineData("other-registry.example.com", false)]
    [InlineData("registry.example.com:5000", false)]
    public async Task An_oci_plugin_repository_hands_its_token_to_the_realm_only_for_its_own_registry(string credentialHost, bool presented)
    {
        var (repo, store) = await RepositoryAsync(PluginRepositoryProvider.Oci, "registry.example.com/ns/plugin", credentialHost);
        string? realmBasic = null;
        var handler = new RouteHandler(request =>
        {
            if (request.RequestUri!.Host == "auth.example.com")
            {
                realmBasic = request.Headers.Authorization?.Parameter;
                return realmBasic is null
                    ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"token":"jwt"}""") };
            }
            if (request.Headers.Authorization?.Parameter == "jwt")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"tags":["1.0.0"]}""") };
            var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            challenge.Headers.TryAddWithoutValidation("WWW-Authenticate", "Bearer realm=\"https://auth.example.com/token\",service=\"registry\"");
            return challenge;
        });
        var client = new OciArtifactClient(new HttpClient(handler),
            new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions())),
            new OciRegistryTokenCache(new FixedClock()), NullLogger<OciArtifactClient>.Instance);

        var grant = await PluginArtifactDownloader.GrantAsync(store, repo, CancellationToken.None);
        var list = () => client.ListTagsAsync(repo.Slug, grant.Token, CancellationToken.None);

        if (presented)
        {
            (await list()).Should().Equal("1.0.0");
            Encoding.UTF8.GetString(Convert.FromBase64String(realmBasic!)).Should().EndWith($":{Token}");
        }
        else
        {
            await list.Should().ThrowAsync<Exception>();
            realmBasic.Should().BeNull();
            handler.Requests.Should().OnlyContain(r => r.Headers.Authorization == null || r.Headers.Authorization.Parameter != Token);
        }
    }
}
