using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintRepositoryServiceSyncTests : IDisposable
{
    private const string ValidEntry =
        """{"id":"kept","name":"Kept","version":"1.0.0","file":"kept.json","checksum":"sha256:x"}""";

    private const string MissingFileEntry =
        """{"id":"missing","name":"Missing","version":"1.0.0","file":"missing.json","checksum":"sha256:x"}""";

    private readonly string databaseName = Guid.NewGuid().ToString();
    private readonly List<ReeveDbContext> contexts = [];
    private readonly ReeveDbContext db;

    private readonly IObjectStorageProvider storage = TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend());
    private readonly BlueprintRepository repo = new(
        Guid.NewGuid(), "community", "https://blueprints.example.com/acme", "main", "/",
        "https://blueprints.example.com/raw/{branch}/{path}", true, BlueprintTrustLevel.Community,
        Guid.NewGuid(), DateTimeOffset.UnixEpoch);

    private readonly ManifestHandler handler = new();
    private readonly Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider syncLocks = Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>();

    public BlueprintRepositoryServiceSyncTests()
    {
        db = NewContext();
        db.BlueprintRepositories.Add(repo);
        db.SaveChanges();
    }

    public void Dispose()
    {
        foreach (var context in contexts)
            context.Dispose();
    }

    private ReeveDbContext NewContext()
    {
        var context = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
        contexts.Add(context);
        return context;
    }

    private BlueprintRepositoryService CreateService() => CreateService(db);

    private BlueprintRepositoryService CreateService(ReeveDbContext context)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        return new(
            db: context, workflowDb: null!, modelRevalidator: null!, workflowTransaction: null!, workflowService: null!,
            draftPublisher: null!, compiler: null!, workflowSecrets: null!, auditWriter: Substitute.For<IAuditWriter>(),
            clock: clock, httpClientFactory: factory,
            bindingValidator: null!, options: Options.Create(new BlueprintsOptions()), objectStorageProvider: storage,
            authorizationService: null!, hostPolicy: new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["blueprints.example.com"] })),
            credentialStore: null!, ssrfGuard: null!,
            blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(),
            scopeFactory: BlueprintUnitOfWorkScopes.Serving(() => CreateService(NewContext())), changeLog: Substitute.For<Reeve.Cluster.IChangeLog>(),
            indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(),
            capabilities: DeploymentCapabilities.All, blockRegistry: null!, syncLocks: syncLocks, marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance);
    }

    private void SeedLiveEntry(string blueprintId)
    {
        var entry = new BlueprintCacheEntry(Guid.NewGuid(), repo.Id, blueprintId, "0.9.0", "sha256:x", false, DateTimeOffset.UnixEpoch);
        db.BlueprintCacheEntries.Add(entry);
        db.SaveChanges();
        var cache = storage.ForCore("blueprint-cache");
        cache.PutBytesAsync(entry.ManifestKey, Encoding.UTF8.GetBytes("{}"), options: null).GetAwaiter().GetResult();
        cache.PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes("{}"), options: null).GetAwaiter().GetResult();
    }

    private async Task<string[]> LiveBlueprintIdsAsync() =>
        await db.BlueprintCacheEntries.AsNoTracking().Where(e => e.RepositoryId == repo.Id)
            .OrderBy(e => e.BlueprintId).Select(e => e.BlueprintId).ToArrayAsync();

    [Fact]
    public async Task A_manual_sync_removes_a_blueprint_deleted_upstream()
    {
        SeedLiveEntry("gone");
        handler.Manifest = $$"""{"schemaVersion":1,"blueprints":[{{ValidEntry}}]}""";

        await CreateService().SyncRepositoryAsync(Guid.NewGuid(), repo.Id);

        (await LiveBlueprintIdsAsync()).Should().Equal("kept");
        (await storage.ForCore("blueprint-cache").ExistsAsync($"{repo.Id}/gone/content")).Should().BeFalse();
        (await storage.ForCore("blueprint-cache").ExistsAsync($"{repo.Id}/kept/content")).Should().BeTrue();
    }

    [Fact]
    public async Task A_repository_whose_revision_cannot_be_resolved_is_fetched_again_on_every_manual_sync()
    {
        handler.Manifest = $$"""{"schemaVersion":1,"blueprints":[{{ValidEntry}}]}""";
        await CreateService().SyncRepositoryAsync(Guid.NewGuid(), repo.Id);
        handler.Manifest = $$"""{"schemaVersion":1,"blueprints":[{{ValidEntry.Replace("kept", "next")}}]}""";

        await CreateService().SyncRepositoryAsync(Guid.NewGuid(), repo.Id);

        (await LiveBlueprintIdsAsync()).Should().Equal("next");
    }

    [Fact]
    public async Task A_manual_sync_that_fails_part_way_leaves_the_live_catalogue_as_it_was()
    {
        SeedLiveEntry("gone");
        handler.Manifest = $$"""{"schemaVersion":1,"blueprints":[{{ValidEntry}},{{MissingFileEntry}}]}""";
        db.ChangeTracker.Clear();

        var act = () => CreateService().SyncRepositoryAsync(Guid.NewGuid(), repo.Id);

        await act.Should().ThrowAsync<HttpRequestException>();
        (await LiveBlueprintIdsAsync()).Should().Equal("gone");
        (await storage.ForCore("blueprint-cache").ExistsAsync($"{repo.Id}/kept/content")).Should().BeFalse();
        (await db.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == repo.Id)).LastSyncError.Should().NotBeNull();
        db.ChangeTracker.Entries<BlueprintRepository>().Should().BeEmpty("the error is written in a unit of work of its own");
    }

    [Fact]
    public async Task A_manual_sync_of_a_repository_removed_while_it_syncs_answers_not_found_and_leaves_nothing_to_save()
    {
        handler.Manifest = $$"""{"schemaVersion":1,"blueprints":[{{ValidEntry}},{{MissingFileEntry}}]}""";
        handler.OnBlueprintFile = () =>
        {
            var other = NewContext();
            other.BlueprintRepositories.Remove(other.BlueprintRepositories.Single(r => r.Id == repo.Id));
            other.SaveChanges();
        };
        db.ChangeTracker.Clear();

        var act = () => CreateService().SyncRepositoryAsync(Guid.NewGuid(), repo.Id);

        await act.Should().ThrowAsync<BlueprintRepositoryNotFoundException>();
        db.ChangeTracker.Entries<BlueprintRepository>().Should().BeEmpty();
        (await db.BlueprintRepositories.AsNoTracking().AnyAsync(r => r.Id == repo.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task A_manifest_entry_that_is_not_a_valid_entry_fails_the_sync_and_keeps_the_live_catalogue()
    {
        SeedLiveEntry("kept");
        handler.Manifest = $$"""{"schemaVersion":1,"blueprints":[{"id":"kept","name":"Kept","version":["not","a","string"]}]}""";

        var act = () => CreateService().SyncRepositoryAsync(Guid.NewGuid(), repo.Id);

        await act.Should().ThrowAsync<InvalidBlueprintManifestException>();
        (await LiveBlueprintIdsAsync()).Should().Equal("kept");
        (await storage.ForCore("blueprint-cache").ExistsAsync($"{repo.Id}/kept/content")).Should().BeTrue();
    }

    [Fact]
    public async Task A_manifest_that_lists_one_blueprint_twice_fails_the_sync_and_keeps_the_live_catalogue()
    {
        SeedLiveEntry("gone");
        handler.Manifest = $$"""{"schemaVersion":1,"blueprints":[{{ValidEntry}},{{ValidEntry}}]}""";

        var act = () => CreateService().SyncRepositoryAsync(Guid.NewGuid(), repo.Id);

        await act.Should().ThrowAsync<InvalidBlueprintManifestException>();
        (await LiveBlueprintIdsAsync()).Should().Equal("gone");
    }

    [Fact]
    public async Task A_manual_sync_while_another_sync_of_the_repository_runs_is_refused_and_changes_nothing()
    {
        SeedLiveEntry("gone");
        handler.Manifest = $$"""{"schemaVersion":1,"blueprints":[{{ValidEntry}}]}""";
        syncLocks.TryAcquireAsync(BlueprintRepositorySynchronizer.SyncLockKey(repo.Id), Arg.Any<CancellationToken>())
            .Returns((Reeve.Infrastructure.Cluster.Mutex.IClusterMutex?)null);

        var act = () => CreateService().SyncRepositoryAsync(Guid.NewGuid(), repo.Id);

        await act.Should().ThrowAsync<BlueprintRepositorySyncInProgressException>();
        (await LiveBlueprintIdsAsync()).Should().Equal("gone");
        (await db.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == repo.Id)).LastSyncError.Should().BeNull();
    }

    [Fact]
    public async Task A_sync_that_loses_its_lock_records_nothing_and_leaves_nothing_for_a_later_save()
    {
        SeedLiveEntry("gone");
        handler.Manifest = $$"""{"schemaVersion":1,"blueprints":[{{ValidEntry}}]}""";
        using var lease = new CancellationTokenSource();
        var heldLock = Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutex>();
        heldLock.Lost.Returns(lease.Token);
        syncLocks.TryAcquireAsync(BlueprintRepositorySynchronizer.SyncLockKey(repo.Id), Arg.Any<CancellationToken>())
            .Returns(heldLock);
        handler.OnBlueprintFile = lease.Cancel;

        var act = () => CreateService().SyncRepositoryAsync(Guid.NewGuid(), repo.Id);

        await act.Should().ThrowAsync<BlueprintRepositorySyncInProgressException>();
        await db.SaveChangesAsync();
        (await LiveBlueprintIdsAsync()).Should().Equal("gone");
        (await db.BlueprintRepositoryReleasesStagings.AsNoTracking().AnyAsync()).Should().BeFalse();
        (await db.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == repo.Id)).LastSyncError.Should().BeNull();
    }

    private sealed class ManifestHandler : HttpMessageHandler
    {
        public string Manifest { get; set; } = """{"schemaVersion":1,"blueprints":[]}""";

        public Action? OnBlueprintFile { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("kept.json", StringComparison.Ordinal) && OnBlueprintFile is { } onBlueprintFile)
            {
                onBlueprintFile();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (path.EndsWith("missing.json", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var body = path.EndsWith("reeve-blueprints.json", StringComparison.Ordinal)
                ? Manifest
                : """{"name":"x","definitionJson":"{\"nodes\":[],\"connections\":[]}"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
