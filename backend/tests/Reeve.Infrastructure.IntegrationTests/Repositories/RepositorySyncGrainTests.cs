using System.Collections.Concurrent;
using System.Formats.Tar;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Application.Widgets;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Repositories.Sync;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Widgets;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Repositories;

[Collection("InfrastructureIntegration")]
public sealed class RepositorySyncGrainTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] Blueprints = ["evening", "morning"];

    private readonly string databaseName = $"repository_sync_grain_{Guid.NewGuid():n}";
    private readonly Guid actorId = Guid.NewGuid();
    private readonly CancellationTokenSource stopping = new();
    private readonly Upstream upstream = new();
    private readonly IOciArtifactClient registry = Substitute.For<IOciArtifactClient>();

    private ReeveDbContext db = null!;
    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync()
    {
        db = await TestDbContextFactory.CreateAsync(databaseName);
        await db.SeedUserAsync(actorId);
        cluster = await BackendTestCluster.StartAsync(2, new SiloSetup(Main, [typeof(RepositorySyncGrain).Assembly]));
    }

    public async ValueTask DisposeAsync()
    {
        await cluster.DisposeAsync();
        await db.DisposeAsync();
        stopping.Dispose();
        upstream.Dispose();
    }

    [Fact]
    public async Task Two_syncs_of_one_blueprint_repository_run_one_after_the_other_and_leave_every_file_in_place()
    {
        var repoId = await SeedBlueprintRepositoryAsync();

        var results = await Task.WhenAll(cluster.Silos.Select(silo => SyncAsync(silo, RepositorySyncKind.Blueprint, repoId)));

        results.Should().AllBeOfType<RepositorySyncResult.Synced>();
        upstream.RequestsFor("evening.json").Should().Be(1, "the second sync waited for the first and found nothing new");
        var live = await db.BlueprintCacheEntries.AsNoTracking().Where(e => e.RepositoryId == repoId).OrderBy(e => e.BlueprintId).ToListAsync();
        live.Select(e => e.BlueprintId).Should().Equal(Blueprints);
        var files = Storage(db).ForCore("blueprint-cache");
        foreach (var entry in live)
        {
            (await files.ExistsAsync(entry.ManifestKey)).Should().BeTrue();
            (await files.ExistsAsync(entry.ContentKey)).Should().BeTrue();
        }

        (await db.BlueprintRepositoryReleasesStagings.AsNoTracking().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_widget_repository_synced_twice_at_once_holds_each_widget_once()
    {
        ServeWidget("clock", "1.0.0");
        var repo = new WidgetRepository(
            Guid.NewGuid(), "Widgets", "https://github.com/owner/widgets", "main", "/", null, true, WidgetTrustLevel.Community, actorId, Now);
        db.WidgetRepositories.Add(repo);
        await db.SaveChangesAsync();

        var results = await Task.WhenAll(cluster.Silos.Select(silo => SyncAsync(silo, RepositorySyncKind.Widget, repo.Id)));

        results.Should().AllBeOfType<RepositorySyncResult.Synced>();
        var entry = (await db.WidgetCacheEntries.AsNoTracking().Where(e => e.RepositoryId == repo.Id).ToListAsync()).Should().ContainSingle().Subject;
        entry.WidgetId.Should().Be("clock");
        (await Storage(db).ForCore("widgets").ExistsAsync(entry.ContentKey)).Should().BeTrue();
    }

    [Fact]
    public async Task An_index_sync_also_syncs_the_repositories_the_index_names()
    {
        var index = new ResourceIndex(
            Guid.NewGuid(), "Acme", "https://github.com/acme/index/raw/main/index.json", "main", priority: 0, credentialId: null,
            createdByUserId: actorId, createdAtUtc: Now);
        db.ResourceIndexes.Add(index);
        await db.SaveChangesAsync();

        (await SyncAsync(cluster.Silos[0], RepositorySyncKind.Index, index.Id)).Should().BeOfType<RepositorySyncResult.Synced>();

        var child = await db.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.OwnerIndexId == index.Id);
        child.LastSyncStatus.Should().Be(BlueprintSyncStatus.Success);
        child.LastSyncError.Should().BeNull();
        (await db.BlueprintCacheEntries.AsNoTracking().CountAsync(e => e.RepositoryId == child.Id)).Should().Be(Blueprints.Length);
    }

    [Theory]
    [InlineData(RepositorySyncKind.Blueprint)]
    [InlineData(RepositorySyncKind.Widget)]
    [InlineData(RepositorySyncKind.Index)]
    public async Task A_repository_that_does_not_exist_is_answered_as_not_found(RepositorySyncKind kind)
    {
        (await SyncAsync(cluster.Silos[0], kind, Guid.NewGuid())).Should().BeOfType<RepositorySyncResult.NotFound>();
    }

    [Fact]
    public async Task A_failed_sync_is_recorded_on_the_repository_and_told_to_the_caller()
    {
        var repoId = await SeedBlueprintRepositoryAsync();
        upstream.ManifestStatus = HttpStatusCode.BadGateway;
        await using var scope = cluster.Silos[1].Main.CreateAsyncScope();

        var sync = () => scope.ServiceProvider.GetRequiredService<IBlueprintRepositoryService>().SyncRepositoryAsync(actorId, repoId);

        var failure = (await sync.Should().ThrowAsync<RepositorySyncFailedException>()).Which;
        var stored = await db.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == repoId);
        stored.LastSyncStatus.Should().Be(BlueprintSyncStatus.Error);
        stored.LastSyncError.Should().Be(failure.Message);
    }

    [Fact]
    public async Task A_sync_under_way_when_the_replica_stops_ends_and_says_so()
    {
        var repoId = await SeedBlueprintRepositoryAsync();
        upstream.HoldManifest = true;
        var sync = SyncAsync(cluster.Silos[0], RepositorySyncKind.Blueprint, repoId);
        await upstream.ManifestAsked.WaitAsync(TimeSpan.FromMinutes(1));

        await stopping.CancelAsync();

        (await sync).Should().BeOfType<RepositorySyncResult.Failed>().Which.Message.Should().Be(RepositorySyncFailure.Interrupted);
        (await db.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == repoId)).LastSyncError.Should().Be(RepositorySyncFailure.Interrupted);
    }

    private Task<RepositorySyncResult> SyncAsync(ClusterSilo silo, RepositorySyncKind kind, Guid id) =>
        silo.Main.GetRequiredService<IRepositorySyncs>().SyncAsync(kind, id, actorId, RepositorySyncTrigger.Requested, CancellationToken.None);

    private async Task<Guid> SeedBlueprintRepositoryAsync()
    {
        var repo = new BlueprintRepository(
            Guid.NewGuid(), "Blueprints", "https://github.com/acme/blueprints", "main", "/", null, true, BlueprintTrustLevel.Community, actorId, Now);
        db.BlueprintRepositories.Add(repo);
        await db.SaveChangesAsync();
        return repo.Id;
    }

    private void Main(IServiceCollection services, string silo)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        services.AddSingleton(lifetime);
        services.AddSingleton<IRepositorySyncs, RepositorySyncs>();
        services.AddScoped<RepositorySyncWork>();
        services.AddScoped(_ => TestDbContextFactory.Create(databaseName, ensureFresh: false));
        services.AddScoped(sp => BlueprintService(sp.GetRequiredService<ReeveDbContext>(), sp));
        services.AddScoped<IBlueprintRepositoryService>(sp => sp.GetRequiredService<BlueprintRepositoryService>());
        services.AddScoped(sp => WidgetService(sp.GetRequiredService<ReeveDbContext>(), sp));
        services.AddScoped<IWidgetRepositoryService>(sp => sp.GetRequiredService<WidgetRepositoryService>());
        services.AddScoped(sp => IndexSync(sp.GetRequiredService<ReeveDbContext>(), sp));
    }

    private BlueprintRepositoryService BlueprintService(ReeveDbContext context, IServiceProvider services) => new(
        db: context, workflowDb: null!, modelRevalidator: null!, workflowTransaction: null!, workflowService: null!,
        draftPublisher: null!, compiler: null!, workflowSecrets: null!, auditWriter: Substitute.For<IAuditWriter>(),
        clock: new TestClock(Now), httpClientFactory: Http(), bindingValidator: null!, options: Options.Create(new BlueprintsOptions()),
        objectStorageProvider: Storage(context), authorizationService: null!, hostPolicy: HostPolicy(),
        credentialStore: Substitute.For<IRepositoryCredentialStore>(), ssrfGuard: null!,
        blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(), scopeFactory: services.GetRequiredService<IServiceScopeFactory>(),
        changeLog: Substitute.For<Reeve.Cluster.IChangeLog>(), indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(),
        capabilities: DeploymentCapabilities.All, blockRegistry: null!, repositorySyncs: services.GetRequiredService<IRepositorySyncs>(),
        marketplaceOptions: Options.Create(new BlueprintMarketplaceOptions()), logger: NullLogger<BlueprintRepositoryService>.Instance);

    private WidgetRepositoryService WidgetService(ReeveDbContext context, IServiceProvider services) => new(
        db: context, auditWriter: Substitute.For<IAuditWriter>(), clock: new TestClock(Now), httpClientFactory: Http(),
        objectStorageProvider: Storage(context), hostPolicy: HostPolicy(), credentialStore: Substitute.For<IRepositoryCredentialStore>(),
        ociClient: registry, ssrfGuard: null!, blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(),
        indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(), capabilities: DeploymentCapabilities.All,
        repositorySyncs: services.GetRequiredService<IRepositorySyncs>());

    private ResourceIndexSyncService IndexSync(ReeveDbContext context, IServiceProvider services)
    {
        var clock = new TestClock(Now);
        return new ResourceIndexSyncService(
            context, Http(), Substitute.For<IRepositoryCredentialStore>(), HostPolicy(),
            new ResourceIndexMaterializationService(
                context, HostPolicy(), clock, Substitute.For<IActivePluginUpdates>(), NullLogger<ResourceIndexMaterializationService>.Instance, Storage(context)),
            Substitute.For<IPluginRepositoryService>(), services.GetRequiredService<IBlueprintRepositoryService>(),
            services.GetRequiredService<IWidgetRepositoryService>(), clock, NullLogger<ResourceIndexSyncService>.Instance);
    }

    private static RepositoryHostPolicy HostPolicy() => new(Options.Create(new RepositoryHostPolicyOptions()));

    private static IObjectStorageProvider Storage(ReeveDbContext context) =>
        TestObjectStorageProviderHelpers.CreateProvider(new DatabaseObjectStorageBackend(
            context, new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider), BackendCapReader.CreateForTests()));

    private IHttpClientFactory Http()
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(upstream, disposeHandler: false));
        return factory;
    }

    private void ServeWidget(string widgetId, string version)
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Ustar, leaveOpen: true))
        {
            foreach (var (name, content) in new[] { ("widget.json", $$"""{"id":"{{widgetId}}","version":"{{version}}"}"""), ("index.js", "tick();") })
            {
                writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) });
            }
        }

        var descriptor = $$"""{"id":"{{widgetId}}","name":"Clock","version":"{{version}}","manifestFile":"widget.json","bundleFiles":["index.js"],"checksum":"sha256:x"}""";
        registry.ListTagsAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns([version]);
        registry.GetPluginDescriptorAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new OciPluginDescriptor(
                Encoding.UTF8.GetBytes(descriptor), "application/json", "sha256:1111", "application/vnd.reeve.widget.layer.v1.tar", "sha256:2222"));
        registry.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(tar.ToArray());
    }

    private sealed class Upstream : HttpMessageHandler
    {
        private const string Index =
            """{"schemaVersion":1,"entries":[{"type":"blueprint","id":"evening","source":"raw","repo":"acme/blueprints","ref":"main","version":"1.0.0"}]}""";

        private readonly ConcurrentDictionary<string, int> requests = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource manifestAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HttpStatusCode ManifestStatus { get; set; } = HttpStatusCode.OK;

        public bool HoldManifest { get; set; }

        public Task ManifestAsked => manifestAsked.Task;

        public int RequestsFor(string file) => requests.GetValueOrDefault(file);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var file = request.RequestUri!.Segments[^1];
            requests.AddOrUpdate(file, 1, (_, count) => count + 1);
            if (request.RequestUri.Host == "api.github.com")
                return Answer(HttpStatusCode.OK, "4f2c1d");
            if (file == "index.json")
                return Answer(HttpStatusCode.OK, Index);
            if (file != "reeve-blueprints.json")
                return Answer(HttpStatusCode.OK, Content(Path.GetFileNameWithoutExtension(file)));

            manifestAsked.TrySetResult();
            if (HoldManifest)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return Answer(ManifestStatus, Manifest());
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body) };

        private static string Manifest() =>
            $$"""{"schemaVersion":1,"blueprints":[{{string.Join(",", Blueprints.Select(id => $$"""{"id":"{{id}}","name":"{{id}}","version":"1.0.0","file":"{{id}}.json","checksum":"{{Checksum(Content(id))}}"}"""))}}]}""";

        private static string Content(string name) =>
            $$"""{"schemaVersion":"1","exportedAtUtc":"2026-05-01T00:00:00+00:00","name":"{{name}}","description":null,"definitionJson":"{\"nodes\":[{\"configuration\":{},\"position\":{\"x\":0,\"y\":0},\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"}],\"edges\":[]}"}""";

        private static string Checksum(string content) =>
            $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)))}";
    }
}
