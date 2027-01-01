using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Egress;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Widgets;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class RepositoryTokenScopeTests
{
    private const string Token = "repo-secret";

    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }

        public bool CarriedToken(string host) =>
            Requests.Where(r => r.RequestUri!.Host == host).Any(CarriesToken);

        public static bool CarriesToken(HttpRequestMessage request) =>
            request.Headers.Contains("PRIVATE-TOKEN")
            || request.Headers.Authorization?.Parameter?.Contains(Token, StringComparison.Ordinal) == true
            || (request.Headers.Authorization?.Scheme == "Basic"
                && Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)).Contains(Token, StringComparison.Ordinal));
    }

    private sealed class RedirectingClientFactory(HttpMessageHandler inner) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new SafeRedirectHandler { InnerHandler = inner }, disposeHandler: false);
    }

    private sealed class CapturingRecorder : IBlockedEgressRecorder
    {
        public List<BlockedEgressSignal> Signals { get; } = new();

        public void Record(BlockedEgressSignal signal) => Signals.Add(signal);
    }

    private static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(location) } };

    private static HttpResponseMessage Ok(string body = "{}") => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static RepositoryHostPolicy Hosts(params string[] hosts) =>
        new(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = hosts }));

    private static HttpClient RedirectingClient(HttpMessageHandler inner) => new RedirectingClientFactory(inner).CreateClient("test");

    [Theory]
    [InlineData("https://raw.githubusercontent.com/acme/bp/main/reeve-blueprints.json", true)]
    [InlineData("https://cdn.example.org/acme/bp/main/reeve-blueprints.json", false)]
    public async Task A_blueprint_token_reaches_only_a_request_inside_its_repository_scope(string requestUrl, bool sent)
    {
        var handler = new ScriptedHandler(_ => Ok());
        var hosts = Hosts("github.com", "raw.githubusercontent.com", "cdn.example.org");

        using var response = await BlueprintRepositorySource.SendAuthorizedGetAsync(
            RedirectingClient(handler), hosts, requestUrl, "https://github.com/acme/bp", Token, CancellationToken.None);

        handler.CarriedToken(new Uri(requestUrl).Host).Should().Be(sent);
    }

    [Theory]
    [InlineData("https://cdn.example.org/{branch}/{path}", true)]
    [InlineData("https://raw.githubusercontent.com/acme/bp/{branch}/{path}", true)]
    [InlineData("https://code.example.org/raw/{branch}/{path}", false)]
    public async Task A_revision_probe_whose_withheld_token_fails_the_request_surfaces_the_withholding_and_otherwise_yields_no_revision(
        string template, bool withheld)
    {
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var repo = new BlueprintRepository(Guid.NewGuid(), "bp", "https://code.example.org/acme/bp", "main", "/", template, true,
            BlueprintTrustLevel.Community, Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        var probe = () => BlueprintRevisionProbe.GetCurrentCommitShaAsync(
            new HttpClient(handler), Hosts("code.example.org", "cdn.example.org", "raw.githubusercontent.com"), repo, Token, CancellationToken.None);

        if (withheld)
            (await probe.Should().ThrowAsync<RepositoryCredentialWithheldException>()).Which.Reason
                .Should().Be(RepositoryCredentialScope.OutOfScopeReason);
        else
            (await probe()).Should().BeNull();
    }

    [Theory]
    [InlineData("https://git.home/acme/bp", "https://raw.githubusercontent.com/acme/bp/main/x.json", false)]
    [InlineData("https://git.home/acme/bp", "https://api.github.com/repos/acme/bp/commits/main", false)]
    [InlineData("https://git.home/acme/bp", "https://git.home/raw/acme/bp/main/x.json", true)]
    [InlineData("https://git.home/acme/bp", "https://git.home:8443/raw/acme/bp/main/x.json", false)]
    [InlineData("https://git.home/acme/bp", "http://git.home/raw/acme/bp/main/x.json", false)]
    [InlineData("https://github.com/acme/bp", "https://api.github.com/repos/acme/bp/commits/main", true)]
    [InlineData("https://github.com/acme/bp", "https://raw.githubusercontent.com/acme/bp/main/x.json", true)]
    [InlineData("https://github.com/acme/bp", "https://codeload.github.com/acme/bp/zip/main", true)]
    [InlineData("https://github.com/acme/bp", "https://git.home/acme/bp", false)]
    public async Task A_blueprint_token_is_sent_to_the_github_family_only_for_a_repository_on_github_and_otherwise_only_to_its_own_authority(
        string repoUrl, string requestUrl, bool sent)
    {
        var handler = new ScriptedHandler(_ => Ok());
        var hosts = Hosts("git.home", "github.com", "api.github.com", "raw.githubusercontent.com", "codeload.github.com");

        using var response = await BlueprintRepositorySource.SendAuthorizedGetAsync(
            RedirectingClient(handler), hosts, requestUrl, repoUrl, Token, CancellationToken.None);

        ScriptedHandler.CarriesToken(handler.Requests.Single()).Should().Be(sent);
    }

    [Theory]
    [InlineData("https://git.home/acme/bp", true)]
    [InlineData("http://git.home/acme/bp", false)]
    [InlineData("https://github.com/acme/bp", true)]
    public void A_credential_is_attachable_only_where_the_request_rule_would_send_it(string repoUrl, bool attachable)
    {
        RepositoryAuthorization.CredentialCanBeScopedTo(repoUrl).Should().Be(attachable);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task A_failure_outside_the_token_scope_is_called_withheld_only_when_the_status_says_access_was_refused(
        HttpStatusCode status, bool withheld)
    {
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(status));
        var send = () => BlueprintRepositorySource.SendAuthorizedGetAsync(
            RedirectingClient(handler), Hosts("cdn.example.org"), "https://cdn.example.org/x.json", "https://github.com/acme/bp",
            Token, CancellationToken.None);

        if (withheld)
            await send.Should().ThrowAsync<RepositoryCredentialWithheldException>();
        else
            (await send()).StatusCode.Should().Be(status);
    }

    [Fact]
    public async Task A_blueprint_token_does_not_follow_a_redirect_off_its_scope()
    {
        var handler = new ScriptedHandler(request => request.RequestUri!.Host == "raw.githubusercontent.com"
            ? Redirect("https://cdn.example.org/blob")
            : Ok());
        var hosts = Hosts("github.com", "raw.githubusercontent.com", "cdn.example.org");

        using var response = await BlueprintRepositorySource.SendAuthorizedGetAsync(
            RedirectingClient(handler), hosts, "https://raw.githubusercontent.com/acme/bp/main/x.json",
            "https://github.com/acme/bp", Token, CancellationToken.None);

        handler.CarriedToken("raw.githubusercontent.com").Should().BeTrue();
        handler.Requests.Should().Contain(r => r.RequestUri!.Host == "cdn.example.org");
        handler.CarriedToken("cdn.example.org").Should().BeFalse();
    }

    [Theory]
    [InlineData("https://cdn.example.org/acme/bp/main/x.json", RepositoryCredentialScope.OutOfScopeReason)]
    [InlineData("https://raw.githubusercontent.com/acme/bp/main/x.json", null)]
    public async Task A_blueprint_request_that_fails_without_its_withheld_token_names_the_withholding(string requestUrl, string? reason)
    {
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var hosts = Hosts("github.com", "raw.githubusercontent.com", "cdn.example.org");

        var send = () => BlueprintRepositorySource.SendAuthorizedGetAsync(
            RedirectingClient(handler), hosts, requestUrl, "https://github.com/acme/bp", Token, CancellationToken.None);

        if (reason is null)
            (await send()).StatusCode.Should().Be(HttpStatusCode.NotFound);
        else
            (await send.Should().ThrowAsync<RepositoryCredentialWithheldException>()).Which.Reason.Should().Be(reason);
    }

    [Theory]
    [InlineData("https://cdn.example.org/blob", true)]
    [InlineData("https://elsewhere.example.net/blob", false)]
    public async Task A_blueprint_redirect_off_the_allowed_hosts_is_refused_and_written_to_the_block_log(string target, bool followed)
    {
        var recorder = new CapturingRecorder();
        var handler = new ScriptedHandler(request => request.RequestUri!.Host == "raw.githubusercontent.com" ? Redirect(target) : Ok());
        var client = new HttpClient(new EgressAttributionHandler("core:blueprints", recorder, new OpenEgressAlerts())
        {
            InnerHandler = new SafeRedirectHandler { InnerHandler = handler },
        });

        var send = () => BlueprintRepositorySource.SendAuthorizedGetAsync(
            client, Hosts("github.com", "raw.githubusercontent.com", "cdn.example.org"),
            "https://raw.githubusercontent.com/acme/bp/main/x.json", "https://github.com/acme/bp", null, CancellationToken.None);

        if (followed)
        {
            (await send()).StatusCode.Should().Be(HttpStatusCode.OK);
            recorder.Signals.Should().BeEmpty();
            return;
        }

        var refused = (await send.Should().ThrowAsync<EgressDestinationRefusedException>()).Which;
        refused.Reason.Should().Be(EgressDestinationRefusedException.RedirectNotAllowedReason);
        refused.RedirectedFrom!.Host.Should().Be("raw.githubusercontent.com");
        refused.Target.Host.Should().Be("elsewhere.example.net");
        handler.Requests.Should().NotContain(r => r.RequestUri!.Host == "elsewhere.example.net");
        var signal = recorder.Signals.Should().ContainSingle().Subject;
        signal.Host.Should().Be("elsewhere.example.net");
        signal.Reason.Should().Be(EgressDestinationRefusedException.RedirectNotAllowedReason);
        signal.Subsystem.Should().Be("core:blueprints");
    }

    [Fact]
    public async Task A_release_widget_token_reaches_its_repository_and_never_an_asset_host_or_a_redirect_off_scope()
    {
        const string releases = """
            [{"tag_name":"v1.0.0","assets":[{"name":"widget.tar.gz","url":"https://github.com/acme/widgets/releases/download/v1.0.0/widget.tar.gz"}]}]
            """;
        var handler = new ScriptedHandler(request => request.RequestUri!.Host switch
        {
            "api.github.com" => Ok(releases),
            "github.com" => Redirect("https://objects.githubusercontent.com/asset"),
            _ => Ok("not a tarball"),
        });
        var credentialId = Guid.NewGuid();
        var store = Substitute.For<IRepositoryCredentialStore>();
        store.GetTokenAsync(credentialId, Arg.Any<CancellationToken>()).Returns(Token);
        var widgets = new WidgetRepositoryService(
            db: null!, auditWriter: null!, clock: null!, httpClientFactory: new RedirectingClientFactory(handler),
            objectStorageProvider: null!, hostPolicy: null!, credentialStore: store, ociClient: null!,
            ssrfGuard: null!, blockedEgressRecorder: new CapturingRecorder(),
            indexesConfig: Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            capabilities: DeploymentCapabilities.All, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(),
            host: Reeve.Application.Versioning.HostRuntimeVersion.Current);
        var repo = new WidgetRepository(Guid.NewGuid(), "w", "https://github.com/acme/widgets", "main", "/", null, true,
            WidgetTrustLevel.Community, Guid.NewGuid(), DateTimeOffset.UnixEpoch, credentialId: credentialId,
            provider: WidgetRepositoryProvider.Release);

        var sync = () => widgets.SyncRepositoryInternalAsync(repo, CancellationToken.None);

        await sync.Should().ThrowAsync<Exception>();
        handler.CarriedToken("api.github.com").Should().BeTrue();
        handler.CarriedToken("github.com").Should().BeTrue();
        handler.Requests.Should().Contain(r => r.RequestUri!.Host == "objects.githubusercontent.com");
        handler.CarriedToken("objects.githubusercontent.com").Should().BeFalse();
    }

    [Fact]
    public async Task A_gitlab_plugin_token_reaches_its_project_and_never_another_project_or_a_redirect_off_scope()
    {
        var handler = new ScriptedHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/g/p/-/package_files/1/download" => Redirect("https://storage.example.com/blob"),
            _ => Ok("[]"),
        });
        var provider = new GitLabPluginProvider(
            new RedirectingClientFactory(handler), Hosts("gitlab.example.com", "storage.example.com"),
            Options.Create(new PluginsOptions { MaxReleasesPerRepo = 30 }), NullLogger<GitLabPluginProvider>.Instance);
        var token = new RepositoryToken("https://gitlab.example.com/g/p", Token);

        await provider.ListReleasesAsync("gitlab.example.com/g/p", token, CancellationToken.None);
        await provider.DownloadManifestAsync("https://gitlab.example.com/other/project/-/raw/main/reeve-plugin.json", token, CancellationToken.None);
        await using (await provider.DownloadAssetAsync("https://gitlab.example.com/g/p/-/package_files/1/download", token, CancellationToken.None)) { }

        ScriptedHandler.CarriesToken(handler.Requests.Single(r => r.RequestUri!.AbsolutePath.StartsWith("/api/v4/projects/", StringComparison.Ordinal))).Should().BeTrue();
        ScriptedHandler.CarriesToken(handler.Requests.Single(r => r.RequestUri!.AbsolutePath.StartsWith("/other/", StringComparison.Ordinal))).Should().BeFalse();
        ScriptedHandler.CarriesToken(handler.Requests.Single(r => r.RequestUri!.AbsolutePath == "/g/p/-/package_files/1/download")).Should().BeTrue();
        handler.CarriedToken("storage.example.com").Should().BeFalse();
    }

    public enum GitLabPluginCall
    {
        ListReleases,
        DownloadManifest,
        DownloadAsset,
    }

    [Theory]
    [InlineData(GitLabPluginCall.ListReleases, "code.example.org/team/plugin", true)]
    [InlineData(GitLabPluginCall.ListReleases, "code.example.org/team/other", false)]
    [InlineData(GitLabPluginCall.ListReleases, "elsewhere.example.net/team/plugin", false)]
    [InlineData(GitLabPluginCall.DownloadManifest, "https://code.example.org/team/plugin/-/raw/main/reeve-plugin.json", true)]
    [InlineData(GitLabPluginCall.DownloadManifest, "https://code.example.org/team/other/-/raw/main/reeve-plugin.json", false)]
    [InlineData(GitLabPluginCall.DownloadManifest, "https://elsewhere.example.net/team/plugin/-/raw/main/reeve-plugin.json", false)]
    [InlineData(GitLabPluginCall.DownloadAsset, "https://code.example.org/team/plugin/-/package_files/1/download", true)]
    [InlineData(GitLabPluginCall.DownloadAsset, "https://code.example.org/team/other/-/package_files/1/download", false)]
    [InlineData(GitLabPluginCall.DownloadAsset, "https://elsewhere.example.net/team/plugin/-/package_files/1/download", false)]
    public async Task A_self_hosted_gitlab_plugin_token_on_a_host_without_gitlab_in_its_name_reaches_only_its_own_project(
        GitLabPluginCall call, string target, bool sent)
    {
        var handler = new ScriptedHandler(_ => Ok("[]"));
        var provider = new GitLabPluginProvider(
            new RedirectingClientFactory(handler), Hosts("code.example.org", "elsewhere.example.net"),
            Options.Create(new PluginsOptions { MaxReleasesPerRepo = 30 }), NullLogger<GitLabPluginProvider>.Instance);
        var repo = new PluginRepository(Guid.NewGuid(), "code.example.org/team/plugin", "plugin", null, true, PluginRepositoryProvider.GitLab,
            Guid.NewGuid(), DateTimeOffset.UnixEpoch, Guid.NewGuid());
        var token = PluginArtifactDownloader.TokenFor(repo, Token);

        switch (call)
        {
            case GitLabPluginCall.ListReleases:
                await provider.ListReleasesAsync(target, token, CancellationToken.None);
                break;
            case GitLabPluginCall.DownloadManifest:
                await provider.DownloadManifestAsync(target, token, CancellationToken.None);
                break;
            default:
                await using (await provider.DownloadAssetAsync(target, token, CancellationToken.None)) { }
                break;
        }

        ScriptedHandler.CarriesToken(handler.Requests.Single()).Should().Be(sent);
    }

    [Theory]
    [InlineData("https://api.github.com/repos/acme/plugin/releases/assets/1", true)]
    [InlineData("https://objects.githubusercontent.com/asset/1", false)]
    public async Task A_github_plugin_token_reaches_only_the_github_hosts(string manifestUrl, bool sent)
    {
        var handler = new ScriptedHandler(_ => Ok());
        var provider = new GitHubPluginProvider(
            new RedirectingClientFactory(handler), Options.Create(new PluginsOptions()), NullLogger<GitHubPluginProvider>.Instance);

        await provider.DownloadManifestAsync(manifestUrl, new RepositoryToken("https://github.com/acme/plugin", Token), CancellationToken.None);

        handler.CarriedToken(new Uri(manifestUrl).Host).Should().Be(sent);
    }

    [Theory]
    [InlineData("https://ghcr.io/token", true)]
    [InlineData("http://ghcr.io/token", false)]
    public async Task An_index_credential_inherited_by_a_ghcr_child_reaches_the_registry_and_only_an_https_realm(string realm, bool presented)
    {
        var handler = new ScriptedHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Ok("""{"token":"exchanged"}"""),
            _ when request.Headers.Authorization?.Parameter == "exchanged" => Ok("""{"tags":["1.0.0"]}"""),
            _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Headers = { WwwAuthenticate = { new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", $"realm=\"{realm}\",service=\"ghcr.io\"") } },
            },
        });
        var client = new OciArtifactClient(new HttpClient(handler), Hosts("ghcr.io"),
            new OciRegistryTokenCache(Substitute.For<ISystemClock>()), NullLogger<OciArtifactClient>.Instance);

        var list = () => client.ListTagsAsync("ghcr.io/acme/plugin", Token, CancellationToken.None);

        if (presented)
            (await list()).Should().Equal("1.0.0");
        else
            await list.Should().ThrowAsync<OciPullException>();
        ScriptedHandler.CarriesToken(handler.Requests.First(r => r.RequestUri!.AbsolutePath.StartsWith("/v2/", StringComparison.Ordinal))).Should().BeTrue();
        handler.Requests.Where(r => r.RequestUri!.AbsolutePath == "/token").Any(ScriptedHandler.CarriesToken).Should().Be(presented);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_redirect_keeps_a_credential_only_where_the_scope_decision_allows_it(bool inScope)
    {
        var handler = new ScriptedHandler(request => request.RequestUri!.AbsolutePath == "/start" ? Redirect("https://repo.example.org/next") : Ok());
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://repo.example.org/start");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
        request.Headers.Add("PRIVATE-TOKEN", Token);
        request.Options.Set(SafeRedirectHandler.CredentialScopeKey, target => inScope || target.AbsolutePath != "/next");

        using var response = await RedirectingClient(handler).SendAsync(request);

        ScriptedHandler.CarriesToken(handler.Requests.Single(r => r.RequestUri!.AbsolutePath == "/next")).Should().Be(inScope);
    }

    private static ResourceIndexSyncService IndexSync(ReeveDbContext db, HttpMessageHandler handler, string token)
    {
        var credentials = Substitute.For<IRepositoryCredentialStore>();
        credentials.GetTokenAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(token);
        return new ResourceIndexSyncService(
            db, new RedirectingClientFactory(handler), credentials,
            new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["raw.githubusercontent.com", "cdn.example.org"] })),
            materialization: null!, pluginRepositories: null!, blueprintRepositories: null!, widgetRepositories: null!,
            clock: Substitute.For<ISystemClock>(), logger: NullLogger<ResourceIndexSyncService>.Instance);
    }

    [Theory]
    [InlineData("https://raw.githubusercontent.com/acme/next", true)]
    [InlineData("https://cdn.example.org/blob", false)]
    public async Task An_index_token_reaches_its_index_authority_and_follows_no_redirect_off_it(string redirectTarget, bool kept)
    {
        var handler = new ScriptedHandler(request => request.RequestUri!.AbsolutePath == "/acme/index/main/index.json"
            ? Redirect(redirectTarget)
            : Ok("""{"schemaVersion":1,"entries":[]}"""));
        using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        var index = new ResourceIndex(Guid.NewGuid(), "idx", "https://raw.githubusercontent.com/acme/index/main/index.json", "main", 0,
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        await IndexSync(db, handler, Token).SyncInternalAsync(index, CancellationToken.None);

        ScriptedHandler.CarriesToken(handler.Requests.First()).Should().BeTrue();
        var followed = handler.Requests.Single(r => r.RequestUri!.AbsolutePath != "/acme/index/main/index.json");
        followed.RequestUri!.AbsoluteUri.Should().Be(redirectTarget);
        ScriptedHandler.CarriesToken(followed).Should().Be(kept);
    }

    [Theory]
    [InlineData("https://gitlab.example.com/g/p/-/package_files/1/download", true)]
    [InlineData("https://gitlab.example.com/g/other/-/package_files/1/download", false)]
    [InlineData("https://storage.example.com/g/p/blob", false)]
    public async Task A_plugin_token_built_for_the_re_puller_reaches_only_a_request_inside_the_repository(string assetUrl, bool sent)
    {
        var repo = new PluginRepository(Guid.NewGuid(), "gitlab.example.com/g/p", "p", null, true, PluginRepositoryProvider.GitLab,
            Guid.NewGuid(), DateTimeOffset.UnixEpoch, Guid.NewGuid());
        var handler = new ScriptedHandler(_ => Ok());
        var provider = new GitLabPluginProvider(
            new RedirectingClientFactory(handler), Hosts("gitlab.example.com", "storage.example.com"),
            Options.Create(new PluginsOptions { MaxReleasesPerRepo = 30 }), NullLogger<GitLabPluginProvider>.Instance);

        await using (await provider.DownloadAssetAsync(assetUrl, PluginArtifactDownloader.TokenFor(repo, Token), CancellationToken.None)) { }

        ScriptedHandler.CarriesToken(handler.Requests.Single()).Should().Be(sent);
    }

    [Theory]
    [InlineData("https://api.github.com/repos/acme/plugin/releases/assets/1", true)]
    [InlineData("https://objects.githubusercontent.com/asset/1", false)]
    public async Task A_withheld_plugin_token_names_the_withholding_when_the_request_fails(string manifestUrl, bool sent)
    {
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var provider = new GitHubPluginProvider(
            new RedirectingClientFactory(handler), Options.Create(new PluginsOptions()), NullLogger<GitHubPluginProvider>.Instance);

        var download = () => provider.DownloadManifestAsync(manifestUrl, new RepositoryToken("https://github.com/acme/plugin", Token), CancellationToken.None);

        if (sent)
            (await download.Should().ThrowAsync<HttpRequestException>()).Which.Should().NotBeOfType<RepositoryCredentialWithheldException>();
        else
            (await download.Should().ThrowAsync<RepositoryCredentialWithheldException>()).Which.Reason
                .Should().Be(RepositoryCredentialScope.OutOfScopeReason);
    }

    [Theory]
    [InlineData("https://gitlab.example.com/g/p/-/package_files/1/download", true)]
    [InlineData("https://gitlab.example.com/g/other/-/package_files/1/download", false)]
    public async Task A_gitlab_plugin_download_refused_for_a_withheld_token_names_the_withholding(string assetUrl, bool sent)
    {
        var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var provider = new GitLabPluginProvider(
            new RedirectingClientFactory(handler), Hosts("gitlab.example.com"),
            Options.Create(new PluginsOptions { MaxReleasesPerRepo = 30 }), NullLogger<GitLabPluginProvider>.Instance);

        var download = () => provider.DownloadAssetAsync(assetUrl, new RepositoryToken("https://gitlab.example.com/g/p", Token), CancellationToken.None);

        if (sent)
            (await download.Should().ThrowAsync<HttpRequestException>()).Which.Should().NotBeOfType<RepositoryCredentialWithheldException>();
        else
            (await download.Should().ThrowAsync<RepositoryCredentialWithheldException>()).Which.Reason
                .Should().Be(RepositoryCredentialScope.OutOfScopeReason);
    }

    [Theory]
    [InlineData("gitlab.example.org", "https://gitlab.example.org/acme/repo", null)]
    [InlineData("github.com", "https://raw.githubusercontent.com/acme/index/main/index.json", null)]
    [InlineData("ghcr.io", "ghcr.io", null)]
    [InlineData("registry.example.org:5000", "registry.example.org:5000", null)]
    [InlineData("gitlab.example.org", "https://gitlab.other.org/acme/repo", RepositoryCredentialAttachRefusedException.HostMismatchReason)]
    [InlineData("github.com", "https://github.com.evil.test/acme/repo", RepositoryCredentialAttachRefusedException.HostMismatchReason)]
    [InlineData("github.com", "https://evil-github.com/acme/repo", RepositoryCredentialAttachRefusedException.HostMismatchReason)]
    [InlineData("github.com", "ghcr.io", null)]
    [InlineData("raw.githubusercontent.com", "ghcr.io", null)]
    [InlineData("ghcr.io", "https://github.com/acme/repo", RepositoryCredentialAttachRefusedException.HostMismatchReason)]
    [InlineData("github.com", "ghcr.io:5000", RepositoryCredentialAttachRefusedException.HostMismatchReason)]
    [InlineData("gitlab.example.org", "https://gitlab.example.org:8443/acme/repo", RepositoryCredentialAttachRefusedException.HostMismatchReason)]
    [InlineData("gitlab.example.org:8443", "https://gitlab.example.org/acme/repo", RepositoryCredentialAttachRefusedException.HostMismatchReason)]
    [InlineData("https://gitlab.example.org/acme", "https://gitlab.example.org/acme/repo", RepositoryCredentialAttachRefusedException.HostUnreadableReason)]
    public void An_attach_is_refused_unless_the_credential_host_covers_the_repository(string storedHost, string repositoryAddress, string? reason)
    {
        RepositoryAuthorization.AttachRefusal(storedHost, repositoryAddress)?.Reason.Should().Be(reason);
        (RepositoryAuthorization.AttachRefusal(storedHost, repositoryAddress) is null).Should().Be(reason is null);
    }
}
