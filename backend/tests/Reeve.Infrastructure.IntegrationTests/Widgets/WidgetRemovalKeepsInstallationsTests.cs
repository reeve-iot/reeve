using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Widgets;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Widgets;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Widgets;

[Collection("InfrastructureIntegration")]
public sealed class WidgetRemovalKeepsInstallationsTests
{
    private const string WidgetId = "clock";

    private const string Url = "ghcr.io/acme/widgets/clock";

    private static readonly Guid AdminId = Guid.NewGuid();

    private static readonly DateTimeOffset Now = new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task An_index_that_stops_listing_a_widget_keeps_the_installed_widget_served()
    {
        await using var db = await NewDatabaseAsync();
        var seed = await SeedAsync(db, install: true);
        await ReplaceEntriesAsync(db, seed.Index);

        await Materialization(db).MaterializeAsync(seed.Index, default);

        await ShouldStayInstalledAndDetachedAsync(db, seed);
    }

    [Fact]
    public async Task An_index_that_moves_a_widget_to_another_address_keeps_the_installed_widget_served()
    {
        await using var db = await NewDatabaseAsync();
        var seed = await SeedAsync(db, install: true);
        await ReplaceEntriesAsync(db, seed.Index, Listing(seed.Index, "ghcr.io/acme/widgets/clock-moved:2.0.0"));

        await Materialization(db).MaterializeAsync(seed.Index, default);

        await ShouldStayInstalledAndDetachedAsync(db, seed);
        (await db.WidgetRepositories.AsNoTracking().SingleAsync(r => r.OwnerIndexId == seed.Index.Id))
            .Url.Should().Be("ghcr.io/acme/widgets/clock-moved");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_withdrawal_without_a_source_keeps_the_repository_in_its_index(bool install)
    {
        await using var db = await NewDatabaseAsync();
        var seed = await SeedAsync(db, install);
        await ReplaceEntriesAsync(db, seed.Index, new ResourceIndexEntry(Guid.NewGuid(), seed.Index.Id, "widget", WidgetId,
            source: null, repo: null, @ref: null, "1.0.0", digest: null, yanked: true, "withdrawn", Now));

        var result = await Materialization(db).MaterializeAsync(seed.Index, default);

        result.Warnings.Should().BeEmpty();
        (await db.WidgetRepositories.AsNoTracking().SingleAsync()).OwnerIndexId.Should().Be(seed.Index.Id);
        if (install)
            await ShouldStayServedAsync(db, seed.InstallationId!.Value);
    }

    [Fact]
    public async Task Removing_an_index_keeps_the_installed_widget_served()
    {
        await using var db = await NewDatabaseAsync();
        var seed = await SeedAsync(db, install: true);

        await Materialization(db).RemoveAllForIndexAsync(seed.Index.Id, default);

        await ShouldStayInstalledAndDetachedAsync(db, seed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_widget_repository_nothing_is_installed_from_is_removed(bool removeIndex)
    {
        await using var db = await NewDatabaseAsync();
        var seed = await SeedAsync(db, install: false);

        if (removeIndex)
        {
            await Materialization(db).RemoveAllForIndexAsync(seed.Index.Id, default);
        }
        else
        {
            await ReplaceEntriesAsync(db, seed.Index);
            await Materialization(db).MaterializeAsync(seed.Index, default);
        }

        (await db.WidgetRepositories.AsNoTracking().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Deleting_a_repository_with_installed_widgets_is_refused_and_names_them()
    {
        await using var db = await NewDatabaseAsync();
        var seed = await SeedAsync(db, install: true);
        await Materialization(db).RemoveAllForIndexAsync(seed.Index.Id, default);
        db.ChangeTracker.Clear();

        var refusal = await Record.ExceptionAsync(() => Widgets(db).DeleteRepositoryAsync(AdminId, seed.RepositoryId));

        refusal.Should().BeOfType<WidgetRepositoryInUseException>().Which.Message.Should().Contain(WidgetId);
        await ShouldStayServedAsync(db, seed.InstallationId!.Value);
    }

    [Fact]
    public async Task Deleting_a_repository_nothing_is_installed_from_removes_it()
    {
        await using var db = await NewDatabaseAsync();
        var seed = await SeedAsync(db, install: false);
        await Materialization(db).RemoveAllForIndexAsync(seed.Index.Id, default);
        db.ChangeTracker.Clear();
        var standalone = new WidgetRepository(Guid.NewGuid(), "Standalone", "ghcr.io/acme/widgets/other", "main", "/",
            null, true, WidgetTrustLevel.Community, AdminId, Now);
        db.WidgetRepositories.Add(standalone);
        await db.SaveChangesAsync();

        await Widgets(db).DeleteRepositoryAsync(AdminId, standalone.Id);

        (await db.WidgetRepositories.AsNoTracking().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_index_that_lists_a_kept_address_again_takes_the_repository_back()
    {
        await using var db = await NewDatabaseAsync();
        var seed = await SeedAsync(db, install: true);
        await ReplaceEntriesAsync(db, seed.Index);
        await Materialization(db).MaterializeAsync(seed.Index, default);
        await ReplaceEntriesAsync(db, seed.Index, Listing(seed.Index, $"{Url}:1.0.0"));

        await Materialization(db).MaterializeAsync(seed.Index, default);

        var repo = await db.WidgetRepositories.AsNoTracking().SingleAsync();
        repo.Id.Should().Be(seed.RepositoryId);
        repo.OwnerIndexId.Should().Be(seed.Index.Id);
        await ShouldStayServedAsync(db, seed.InstallationId!.Value);
    }

    [Theory]
    [InlineData(Removal.UnlistedEntry)]
    [InlineData(Removal.RemovedIndex)]
    [InlineData(Removal.DeletedRepository)]
    public async Task An_installation_committed_while_the_removal_waits_is_not_deleted(Removal removal)
    {
        var database = $"widget_removal_{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(database);
        var seed = await SeedAsync(db, install: false);
        if (removal == Removal.UnlistedEntry)
            await ReplaceEntriesAsync(db, seed.Index);
        if (removal == Removal.DeletedRepository)
        {
            await db.WidgetRepositories.ExecuteUpdateAsync(set => set.SetProperty(r => r.OwnerIndexId, (Guid?)null));
            db.ChangeTracker.Clear();
        }

        await using var installer = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);
        await using var probe = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);
        await using var installing = await installer.Database.BeginTransactionAsync();
        var installation = new WidgetInstallation(Guid.NewGuid(), seed.RepositoryId, WidgetId, "1.0.0", null, Now, AdminId);
        installer.WidgetInstallations.Add(installation);
        await installer.SaveChangesAsync();

        var removing = Record.ExceptionAsync(() => removal switch
        {
            Removal.UnlistedEntry => Materialization(db).MaterializeAsync(seed.Index, default),
            Removal.RemovedIndex => Materialization(db).RemoveAllForIndexAsync(seed.Index.Id, default),
            _ => Widgets(db).DeleteRepositoryAsync(AdminId, seed.RepositoryId),
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (await probe.Database.SqlQueryRaw<int>(
                   "SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'")
                   .SingleAsync(timeout.Token) == 0)
            await Task.Delay(10, timeout.Token);
        await installing.CommitAsync();
        var failure = await removing;

        if (removal == Removal.DeletedRepository)
            failure.Should().BeOfType<WidgetRepositoryInUseException>();
        else
            failure.Should().BeNull();
        (await probe.WidgetInstallations.AsNoTracking().AnyAsync(i => i.Id == installation.Id)).Should().BeTrue();
    }

    public enum Removal
    {
        UnlistedEntry,
        RemovedIndex,
        DeletedRepository,
    }

    private static Task<ReeveDbContext> NewDatabaseAsync() =>
        TestDbContextFactory.CreateAsync($"widget_removal_{Guid.NewGuid():N}");

    private sealed record Seed(ResourceIndex Index, Guid RepositoryId, Guid? InstallationId);

    private static ResourceIndexEntry Listing(ResourceIndex index, string reference) =>
        new(Guid.NewGuid(), index.Id, "widget", WidgetId, "oci", repo: null, reference, "1.0.0", digest: null,
            yanked: false, reason: null, Now);

    private static async Task<Seed> SeedAsync(ReeveDbContext db, bool install)
    {
        await db.SeedUserAsync(AdminId);
        var index = new ResourceIndex(Guid.NewGuid(), "Index", "https://gitlab.com/acme/index/-/raw/main/index.json",
            "main", priority: 100, credentialId: null, createdByUserId: AdminId, createdAtUtc: Now);
        db.ResourceIndexes.Add(index);
        db.ResourceIndexEntries.Add(Listing(index, $"{Url}:1.0.0"));
        await db.SaveChangesAsync();
        await Materialization(db).MaterializeAsync(index, default);
        var repo = await db.WidgetRepositories.AsNoTracking().SingleAsync();

        var entry = new WidgetCacheEntry(Guid.NewGuid(), repo.Id, WidgetId, "1.0.0", "sha256:deadbeef", isTampered: false, Now);
        db.WidgetCacheEntries.Add(entry);
        await db.SaveChangesAsync();
        var storage = Storage(db).ForCore("widgets");
        await storage.PutBytesAsync(entry.CacheFileKeyPrefix + "bundle.js", Encoding.UTF8.GetBytes("widget();"));
        await storage.PutBytesAsync(entry.ManifestKey, Encoding.UTF8.GetBytes(
            $$"""{"id":"{{WidgetId}}","name":"Clock","version":"1.0.0","manifestFile":"widget.json","bundleFiles":["bundle.js"],"checksum":"sha256:deadbeef"}"""));
        await storage.PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes($$"""{"id":"{{WidgetId}}"}"""));
        db.ChangeTracker.Clear();

        Guid? installationId = install
            ? (await Widgets(db).InstallWidgetAsync(AdminId, repo.Id, WidgetId, default)).Id
            : null;
        db.ChangeTracker.Clear();
        return new Seed(await db.ResourceIndexes.SingleAsync(), repo.Id, installationId);
    }

    private static async Task ReplaceEntriesAsync(ReeveDbContext db, ResourceIndex index, params ResourceIndexEntry[] entries)
    {
        await db.ResourceIndexEntries.Where(e => e.IndexId == index.Id).ExecuteDeleteAsync();
        db.ResourceIndexEntries.AddRange(entries);
        await db.SaveChangesAsync();
    }

    private static async Task ShouldStayInstalledAndDetachedAsync(ReeveDbContext db, Seed seed)
    {
        var repo = await db.WidgetRepositories.AsNoTracking().SingleAsync(r => r.Id == seed.RepositoryId);
        repo.OwnerIndexId.Should().BeNull();
        await ShouldStayServedAsync(db, seed.InstallationId!.Value);
    }

    private static async Task ShouldStayServedAsync(ReeveDbContext db, Guid installationId)
    {
        var file = await Widgets(db).GetInstalledFileAsync(installationId, "bundle.js", default);
        Encoding.UTF8.GetString(file.Content).Should().Be("widget();");
        (await Widgets(db).GetInstalledRuntimeAsync(installationId, default)).BundleFiles.Should().Equal("bundle.js");
        (await db.WidgetInstallations.AsNoTracking().AnyAsync(i => i.Id == installationId)).Should().BeTrue();
    }

    private static ResourceIndexMaterializationService Materialization(ReeveDbContext db) => new(
        db, new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions())), new TestClock(Now),
        Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
        NullLogger<ResourceIndexMaterializationService>.Instance, Substitute.For<IObjectStorageProvider>());

    private static IObjectStorageProvider Storage(ReeveDbContext db) => TestObjectStorageProviderHelpers.CreateProvider(
        new DatabaseObjectStorageBackend(
            db, new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider), BackendCapReader.CreateForTests()));

    private static WidgetRepositoryService Widgets(ReeveDbContext db) => new(
        db, Substitute.For<IAuditWriter>(), new TestClock(Now), httpClientFactory: null!, Storage(db),
        hostPolicy: null!, credentialStore: null!, ociClient: null!, ssrfGuard: null!,
        blockedEgressRecorder: null!, indexesConfig: Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
        capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
        repositorySyncs: Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), host: Reeve.Application.Versioning.HostRuntimeVersion.Current);
}
