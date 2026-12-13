using System.Net;
using Reeve.Infrastructure.Configuration.Managed;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Application.Configuration;
using Reeve.Application.Repositories;
using Reeve.Application.Widgets;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Widgets;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class RepositoryCredentialScopeRefusalTests
{
    private sealed class NullRecorder : IBlockedEgressRecorder
    {
        public void Record(BlockedEgressSignal signal) { }
    }

    private static SsrfGuard GuardRejectingEveryHost() =>
        Reeve.Infrastructure.Tests.Security.TestEgressAllowlistProvider.GuardWith(
            new Reeve.Infrastructure.Tests.Security.TestAllowlist { AllowedHosts = ["allowed.example.com"] });

    private sealed class RecordingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FixedClock : ISystemClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    private static readonly Guid CredentialId = Guid.NewGuid();

    private static IRepositoryCredentialStore Credentials()
    {
        var store = Substitute.For<IRepositoryCredentialStore>();
        store.GetTokenAsync(CredentialId, Arg.Any<CancellationToken>()).Returns("glpat-secret");
        return store;
    }

    private static BlueprintRepositoryService Blueprints(HttpMessageHandler? http = null, ReeveDbContext? db = null) => new(
        db: db!, workflowDb: null!, modelRevalidator: null!, workflowTransaction: null!, workflowService: null!,
        draftPublisher: null!, compiler: null!, workflowSecrets: null!, auditWriter: null!,
        clock: null!, httpClientFactory: http is null ? null! : new SingleClientFactory(http),
        bindingValidator: null!, options: null!, objectStorageProvider: null!, authorizationService: null!,
        hostPolicy: null!, credentialStore: Credentials(), ssrfGuard: GuardRejectingEveryHost(), blockedEgressRecorder: new NullRecorder(),
        scopeFactory: null!, NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(), capabilities: DeploymentCapabilities.All, blockRegistry: null!, syncLocks: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance);

    private static WidgetRepositoryService Widgets(HttpMessageHandler? http = null) => new(
        db: null!, auditWriter: null!, clock: null!, httpClientFactory: http is null ? null! : new SingleClientFactory(http),
        objectStorageProvider: null!, hostPolicy: null!, credentialStore: Credentials(), ociClient: null!,
        ssrfGuard: GuardRejectingEveryHost(), blockedEgressRecorder: new NullRecorder(), indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
        capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);

    private static ReeveDbContext InMemoryDb() => new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);

    private static RepositoryHostPolicy BlueprintHosts() =>
        new(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["gitlab.example.org"] }));

    private static ResourceIndexService Indexes(ReeveDbContext? db = null)
    {
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions()));
        var materialization = db is null
            ? null!
            : new ResourceIndexMaterializationService(db, hostPolicy, new FixedClock(),
                Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(), NullLogger<ResourceIndexMaterializationService>.Instance, Reeve.Infrastructure.Tests.ObjectStorage.TestObjectStorageHelpers.CreateProvider(new Reeve.Infrastructure.Tests.ObjectStorage.InMemoryObjectStorageBackend()));
        return new ResourceIndexService(db!, hostPolicy, syncService: null!, materialization, Substitute.For<IAuditWriter>(),
            GuardRejectingEveryHost(), new NullRecorder(), new FixedClock(), indexesConfig: new IndexesConfigFromRows(db!),
            managedRows: new ManagedIndexRows(db!, new IndexesConfigFromRows(db!), materialization, new FixedClock()));
    }

    [Theory]
    [InlineData("https://gitlab.example.org", true, true)]
    [InlineData("https://gitlab.example.org/", true, true)]
    [InlineData("http://gitlab.example.org/acme/blueprints", true, true)]
    [InlineData("https://gitlab.example.org/acme/blueprints", true, false)]
    [InlineData("https://gitlab.example.org", false, false)]
    public async Task A_blueprint_repository_refuses_a_credential_its_url_cannot_scope(string url, bool withCredential, bool refused)
    {
        var act = () => Blueprints().AddRepositoryAsync(
            Guid.NewGuid(),
            new AddBlueprintRepositoryRequest("bp", url, "main", "Community", CredentialId: withCredential ? Guid.NewGuid() : null),
            cancellationToken: CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<InvalidBlueprintRepositoryUrlException>();
        (thrown.Which.Reason == RepositoryAuthorization.UnscopedCredentialReason).Should().Be(refused,
            "the guard that follows rejects every host, so any other refusal means the credential check let the URL through");
    }

    [Theory]
    [InlineData("https://gitlab.example.org", true, true)]
    [InlineData("http://gitlab.example.org/acme/widgets", true, true)]
    [InlineData("https://gitlab.example.org/acme/widgets", true, false)]
    [InlineData("https://gitlab.example.org", false, false)]
    public async Task A_release_widget_repository_refuses_a_credential_its_url_cannot_scope(string url, bool withCredential, bool refused)
    {
        var act = () => Widgets().AddRepositoryAsync(
            Guid.NewGuid(),
            new AddWidgetRepositoryRequest("w", url, "main", "Community", withCredential ? Guid.NewGuid() : null, Provider: "Release"),
            cancellationToken: CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<InvalidWidgetRepositoryUrlException>();
        (thrown.Which.Reason == RepositoryAuthorization.UnscopedCredentialReason).Should().Be(refused,
            "the guard that follows rejects every host, so any other refusal means the credential check let the URL through");
    }

    [Theory]
    [InlineData("http://gitlab.com/api/v4/projects/acme%2Findex/repository/files/index.json/raw", true, true)]
    [InlineData("https://gitlab.com/api/v4/projects/acme%2Findex/repository/files/index.json/raw", true, false)]
    [InlineData("http://gitlab.com/api/v4/projects/acme%2Findex/repository/files/index.json/raw", false, false)]
    public async Task An_index_refuses_a_credential_on_a_url_that_is_not_https(string url, bool withCredential, bool refused)
    {
        var act = () => Indexes().AddIndexAsync(
            Guid.NewGuid(), new AddResourceIndexRequest("idx", url, "main", 0, withCredential ? CredentialId : null), CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<InvalidResourceIndexUrlException>();
        (thrown.Which.Reason == RepositoryAuthorization.UnscopedCredentialReason).Should().Be(refused);
    }

    [Theory]
    [InlineData("http://gitlab.com/index.json", true)]
    [InlineData("https://gitlab.com/index.json", false)]
    public async Task Updating_an_index_refuses_a_credential_its_stored_url_cannot_carry(string storedUrl, bool refused)
    {
        using var db = InMemoryDb();
        var index = new ResourceIndex(Guid.NewGuid(), "idx", storedUrl, "main", priority: 0, credentialId: null,
            createdByUserId: Guid.NewGuid(), createdAtUtc: DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(index);
        await db.SaveChangesAsync();

        var act = () => Indexes(db).UpdateIndexAsync(
            Guid.NewGuid(), index.Id, new UpdateResourceIndexRequest(null, null, null, null, CredentialId, null, null), CancellationToken.None);

        if (refused)
            (await act.Should().ThrowAsync<InvalidResourceIndexUrlException>()).Which.Reason.Should().Be(RepositoryAuthorization.UnscopedCredentialReason);
        else
            await act.Should().NotThrowAsync();
        (await db.ResourceIndexes.SingleAsync()).CredentialId.Should().Be(refused ? null : CredentialId);
    }

    [Theory]
    [InlineData("https://gitlab.example.org:8443/acme/bp", "https://gitlab.example.org:8443/api/v4/projects/acme%2Fbp/repository/commits/main", true)]
    [InlineData("https://gitlab.example.org/acme/bp/-/tree/main", "https://gitlab.example.org/api/v4/projects/acme%2Fbp/repository/commits/main", true)]
    [InlineData("http://gitlab.example.org/acme/bp", "https://gitlab.example.org/api/v4/projects/acme%2Fbp/repository/commits/main", false)]
    public async Task The_blueprint_commit_lookup_follows_the_repository_credential_rule(string repoUrl, string expectedRequest, bool tokenSent)
    {
        var handler = new RecordingHandler(HttpStatusCode.NotFound);
        var repo = new BlueprintRepository(Guid.NewGuid(), "bp", repoUrl, "main", "/", null, true,
            BlueprintTrustLevel.Community, Guid.NewGuid(), DateTimeOffset.UnixEpoch);

        await BlueprintRevisionProbe.GetCurrentCommitShaAsync(new HttpClient(handler), BlueprintHosts(), repo, "glpat-secret", CancellationToken.None);

        var request = handler.Requests.Should().ContainSingle().Subject;
        request.RequestUri.Should().Be(new Uri(expectedRequest));
        request.Headers.Contains("PRIVATE-TOKEN").Should().Be(tokenSent);
    }

    [Theory]
    [InlineData("http://gitlab.example.org/acme/bp", "gitlab.example.org", true)]
    [InlineData("https://gitlab.example.org/acme/bp", "gitlab.example.org", false)]
    [InlineData("https://gitlab.example.org/acme/bp", "gitlab.com", true)]
    public async Task A_blueprint_sync_withholds_credentials_outside_their_scope(string repoUrl, string credentialHost, bool withheld)
    {
        var handler = new RecordingHandler(HttpStatusCode.NotFound);
        var repo = new BlueprintRepository(Guid.NewGuid(), "bp", repoUrl, "main", "/", null, true,
            BlueprintTrustLevel.Community, Guid.NewGuid(), DateTimeOffset.UnixEpoch, credentialId: CredentialId);

        using var db = InMemoryDb();
        db.RepositoryCredentials.Add(new RepositoryCredential(
            CredentialId, credentialHost, "GitLab", "encrypted", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var credentials = Credentials();
        var staging = new BlueprintRepositoryStaging(
            new SingleClientFactory(handler), credentials, clock: null!, options: null!,
            new BlueprintCacheBlobs(objectStorageProvider: null!), scopeFactory: null!,
            BlueprintHosts(), Substitute.For<IFeatureConfig<IndexesConfig>>());
        var act = () => staging.SyncToStagingAsync(db, repo, fetchWhenRevisionUnknown: true, CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<Exception>();
        (thrown.Which is RepositoryCredentialWithheldException).Should().Be(withheld);
        await credentials.Received(withheld ? 0 : 1).GetTokenAsync(CredentialId, Arg.Any<CancellationToken>());
        handler.Requests.Should().NotBeEmpty().And.OnlyContain(r => r.Headers.Contains("PRIVATE-TOKEN") == !withheld);
        repo.LastSyncError.Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_declared_index_token_can_only_be_used_by_its_own_blueprint_repository(bool owned)
    {
        var indexId = Guid.NewGuid();
        var index = new IndexConfig(indexId, "idx", "https://gitlab.com/index.json", "main", 0, true,
            CredentialId, Token: new IndexToken("synthetic"));
        var indexes = Substitute.For<IFeatureConfig<IndexesConfig>>();
        indexes.IsManaged.Returns(true);
        indexes.TryGet().Returns(new IndexesConfig([index]));
        var repo = new BlueprintRepository(Guid.NewGuid(), "bp", "https://gitlab.example.org/acme/bp",
            "main", "/", null, true, BlueprintTrustLevel.Community, Guid.NewGuid(), DateTimeOffset.UnixEpoch,
            ownerIndexId: owned ? indexId : null, credentialId: CredentialId);
        var handler = new RecordingHandler(HttpStatusCode.NotFound);
        var credentials = Credentials();
        using var db = InMemoryDb();
        var staging = new BlueprintRepositoryStaging(
            new SingleClientFactory(handler), credentials, clock: null!, options: null!,
            new BlueprintCacheBlobs(objectStorageProvider: null!), scopeFactory: null!, BlueprintHosts(), indexes);

        var sync = () => staging.SyncToStagingAsync(db, repo, fetchWhenRevisionUnknown: true, CancellationToken.None);

        await sync.Should().ThrowAsync<Exception>();
        await credentials.Received(owned ? 1 : 0).GetTokenAsync(CredentialId, Arg.Any<CancellationToken>());
        handler.Requests.Should().NotBeEmpty().And.OnlyContain(r => r.Headers.Contains("PRIVATE-TOKEN") == owned);
    }

    [Theory]
    [InlineData("http://gitlab.example.org/acme/widgets", true)]
    [InlineData("https://gitlab.example.org/acme/widgets", false)]
    public async Task A_widget_sync_that_finds_nothing_without_its_withheld_credential_says_so(string repoUrl, bool withheld)
    {
        var handler = new RecordingHandler(HttpStatusCode.NotFound);
        var repo = new WidgetRepository(Guid.NewGuid(), "w", repoUrl, "main", "/", null, true,
            WidgetTrustLevel.Community, Guid.NewGuid(), DateTimeOffset.UnixEpoch, credentialId: CredentialId,
            provider: WidgetRepositoryProvider.Release);

        var act = () => Widgets(handler).SyncRepositoryInternalAsync(repo, CancellationToken.None);

        if (withheld)
            await act.Should().ThrowAsync<RepositoryCredentialWithheldException>();
        else
            await act.Should().NotThrowAsync();
        handler.Requests.Should().ContainSingle().Which.Headers.Contains("PRIVATE-TOKEN").Should().Be(!withheld);
        (repo.LastSyncError is not null).Should().Be(withheld);
    }
}
