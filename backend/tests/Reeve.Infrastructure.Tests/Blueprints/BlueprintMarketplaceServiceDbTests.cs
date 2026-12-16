using System.Text;
using Reeve.Infrastructure.Configuration.Managed;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Blueprints;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.ObjectStorage;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintMarketplaceServiceDbTests
{
    private static readonly Guid Installer = Guid.NewGuid();

    private static ReeveDbContext CreateDb()
    {
        var opts = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new ReeveDbContext(opts);
    }

    private static IOptions<BlueprintMarketplaceOptions> DefaultOptions(int keepLastVersions = 5, int recentDays = 30)
        => Options.Create(new BlueprintMarketplaceOptions
        {
            KeepLastVersions = keepLastVersions,
            MarketplacePageSize = 30,
            RecentUpdatesDays = recentDays,
        });

    private static ISystemClock Clock(DateTimeOffset? now = null)
    {
        var c = Substitute.For<ISystemClock>();
        c.UtcNow.Returns(now ?? new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero));
        return c;
    }

    private static IAuditWriter NoOpAudit()
    {
        var a = Substitute.For<IAuditWriter>();
        a.WriteAsync(Arg.Any<Application.Auditing.AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        return a;
    }

    private static IObjectStorageProvider CreateObjectStorageProvider()
        => TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend());

    private static BlueprintMarketplaceService MakeService(
        ReeveDbContext db,
        ISystemClock? clock = null,
        BlueprintMarketplaceOptions? options = null,
        IObjectStorageProvider? objectStorageProvider = null)
    {
        var opts = Options.Create(options ?? new BlueprintMarketplaceOptions
        {
            KeepLastVersions = 5,
            MarketplacePageSize = 30,
            RecentUpdatesDays = 30,
        });
        return new BlueprintMarketplaceService(db, null!, null!, NoOpAudit(), clock ?? Clock(), opts,
            objectStorageProvider ?? CreateObjectStorageProvider(), Substitute.For<Reeve.Application.Authorization.IAuthorizationService>(), Options.Create(new BlueprintsOptions()), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), indexes: new IndexesConfigFromRows(db), DeploymentCapabilities.All, new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], [], true));
    }

    private static Guid SeedRepo(ReeveDbContext db, string url = "https://github.com/owner/repo", bool enabled = true)
    {
        var repoId = Guid.NewGuid();
        db.BlueprintRepositories.Add(new BlueprintRepository(
            repoId, $"Repo-{repoId:N}", url, "main", "/",
            null, enabled, BlueprintTrustLevel.Community,
            Guid.NewGuid(), DateTimeOffset.UtcNow));
        db.SaveChanges();
        return repoId;
    }

    private static void SeedCacheEntry(
        ReeveDbContext db,
        IObjectStorageProvider objectStorageProvider,
        Guid repoId,
        string slug,
        string name,
        string? category = null,
        string? description = null,
        string[]? tags = null,
        string version = "1.0.0",
        DateTimeOffset? fetchedUtc = null)
    {
        var manifest = new Dictionary<string, object?>
        {
            ["id"] = slug,
            ["name"] = name,
            ["version"] = version,
            ["file"] = $"{slug}.json",
            ["checksum"] = "abc123",
            ["tags"] = tags ?? [],
            ["minPlatformVersion"] = null,
            ["author"] = "Test Author",
            ["description"] = description ?? $"Description for {name}",
        };
        if (category is not null)
            manifest["category"] = category;

        var entryId = Guid.NewGuid();
        var entry = new BlueprintCacheEntry(
            entryId, repoId, slug, version,
            "sha256-abc123",
            false,
            fetchedUtc ?? DateTimeOffset.UtcNow);
        db.BlueprintCacheEntries.Add(entry);
        db.SaveChanges();

        var cacheStorage = objectStorageProvider.ForCore("blueprint-cache");
        var manifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest));
        var contentBytes = Encoding.UTF8.GetBytes(
            """{"schemaVersion":"1","exportedAtUtc":"2026-05-01T00:00:00+00:00","name":"x","description":null,"definitionJson":"{\"nodes\":[],\"connections\":[]}"}""");
        cacheStorage.PutBytesAsync(entry.ManifestKey, manifestBytes, options: null).GetAwaiter().GetResult();
        cacheStorage.PutBytesAsync(entry.ContentKey, contentBytes, options: null).GetAwaiter().GetResult();
    }

    private static void SeedInstall(
        ReeveDbContext db,
        Guid repoId,
        string slug,
        string version,
        bool isDeleted = false,
        DateTimeOffset? installedAt = null,
        Guid? installedBy = null)
    {
        var install = new BlueprintInstall(
            Guid.NewGuid(), repoId, slug, version,
            installedAt ?? DateTimeOffset.UtcNow, installedBy ?? Installer);
        if (isDeleted)
            install.SoftDelete(DateTimeOffset.UtcNow);
        db.BlueprintInstalls.Add(install);
        db.SaveChanges();
    }

    [Fact]
    public async Task ListAsync_CategoryFilter_ReturnsOnlyMatchingCategory()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "lighting-bp", "Motion Lights", category: "Lighting");
        SeedCacheEntry(db, provider, repoId, "security-bp", "Door Alarm", category: "Security");

        var svc = MakeService(db, objectStorageProvider: provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest("Lighting", null, null, null));

        result.Items.Should().ContainSingle(i => i.BlueprintSlug == "lighting-bp");
        result.Items.Should().NotContain(i => i.BlueprintSlug == "security-bp");
    }

    [Fact]
    public async Task ListAsync_CategoryFilter_IsCaseInsensitive()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "lighting-bp", "Motion Lights", category: "Lighting");

        var svc = MakeService(db, objectStorageProvider: provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest("LIGHTING", null, null, null));

        result.Items.Should().ContainSingle(i => i.BlueprintSlug == "lighting-bp");
    }

    [Fact]
    public async Task ListAsync_RepoFilter_ReturnsOnlyMatchingRepo()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repo1 = SeedRepo(db);
        var repo2 = SeedRepo(db);
        SeedCacheEntry(db, provider, repo1, "bp-from-repo1", "Blueprint Repo1");
        SeedCacheEntry(db, provider, repo2, "bp-from-repo2", "Blueprint Repo2");

        var svc = MakeService(db, objectStorageProvider: provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest(null, repo1, null, null));

        result.Items.Should().ContainSingle(i => i.RepositoryId == repo1);
        result.Items.Should().NotContain(i => i.RepositoryId == repo2);
    }

    [Fact]
    public async Task ListAsync_HasRecentUpdatesFilter_ExcludesOldEntries()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var fixedNow = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var repoId = SeedRepo(db);

        SeedCacheEntry(db, provider, repoId, "recent-bp", "Recent Blueprint",
            fetchedUtc: fixedNow.AddDays(-5));
        SeedCacheEntry(db, provider, repoId, "old-bp", "Old Blueprint",
            fetchedUtc: fixedNow.AddDays(-45));

        var svc = MakeService(db, clock: Clock(fixedNow), objectStorageProvider: provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest(null, null, null, true));

        result.Items.Should().ContainSingle(i => i.BlueprintSlug == "recent-bp");
        result.Items.Should().NotContain(i => i.BlueprintSlug == "old-bp");
    }

    [Fact]
    public async Task ListAsync_HasRecentUpdatesFilter_False_DoesNotFilter()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var fixedNow = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "recent-bp", "Recent Blueprint", fetchedUtc: fixedNow.AddDays(-5));
        SeedCacheEntry(db, provider, repoId, "old-bp", "Old Blueprint", fetchedUtc: fixedNow.AddDays(-45));

        var svc = MakeService(db, clock: Clock(fixedNow), objectStorageProvider: provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest(null, null, null, false));

        result.Items.Should().HaveCount(2);
    }

    [Fact]
    public async Task ListAsync_ExcludesEntriesFromDisabledRepos()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var enabledRepo = SeedRepo(db, enabled: true);
        var disabledRepo = SeedRepo(db, enabled: false);
        SeedCacheEntry(db, provider, enabledRepo, "enabled-bp", "Enabled Blueprint");
        SeedCacheEntry(db, provider, disabledRepo, "disabled-bp", "Disabled Blueprint");

        var svc = MakeService(db, objectStorageProvider: provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest(null, null, null, null));

        result.Items.Should().ContainSingle(i => i.BlueprintSlug == "enabled-bp");
        result.Items.Should().NotContain(i => i.BlueprintSlug == "disabled-bp");
    }

    [Fact]
    public async Task ListAsync_Search_MatchesNameCaseInsensitive()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "motion-lights", "Motion Lights");
        SeedCacheEntry(db, provider, repoId, "temp-alert", "Temperature Alert");

        var svc = MakeService(db, objectStorageProvider: provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest(null, null, "MOTION", null));

        result.Items.Should().ContainSingle(i => i.BlueprintSlug == "motion-lights");
        result.Items.Should().NotContain(i => i.BlueprintSlug == "temp-alert");
    }

    [Fact]
    public async Task ListAsync_Search_MatchesDescriptionCaseInsensitive()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "bp1", "Blueprint One", description: "Turns on lights automatically");
        SeedCacheEntry(db, provider, repoId, "bp2", "Blueprint Two", description: "Monitors temperature");

        var svc = MakeService(db, objectStorageProvider: provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest(null, null, "LIGHTS", null));

        result.Items.Should().ContainSingle(i => i.BlueprintSlug == "bp1");
        result.Items.Should().NotContain(i => i.BlueprintSlug == "bp2");
    }

    [Fact]
    public async Task ListAsync_Search_MatchesTagsCaseInsensitive()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "security-bp", "Security Blueprint", tags: ["Security", "Alert"]);
        SeedCacheEntry(db, provider, repoId, "lighting-bp", "Lighting Blueprint", tags: ["Lighting", "Automation"]);

        var svc = MakeService(db, objectStorageProvider: provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest(null, null, "alert", null));

        result.Items.Should().ContainSingle(i => i.BlueprintSlug == "security-bp");
        result.Items.Should().NotContain(i => i.BlueprintSlug == "lighting-bp");
    }

    [Fact]
    public async Task ListAsync_Search_ReturnsNothingWhenNoMatch()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "motion-lights", "Motion Lights");

        var svc = MakeService(db, objectStorageProvider: provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest(null, null, "nonexistent-xyz", null));

        result.Items.Should().BeEmpty();
        result.TotalCount.Should().Be(0);
    }

    [Fact]
    public async Task ListAsync_Pagination_FirstPageReturnsCorrectCount()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        for (var i = 0; i < 10; i++)
            SeedCacheEntry(db, provider, repoId, $"bp-{i}", $"Blueprint {i:00}");

        var svc = MakeService(db, objectStorageProvider: provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest(null, null, null, null, Page: 1, PageSize: 4));

        result.Items.Should().HaveCount(4);
        result.TotalCount.Should().Be(10);
        result.Page.Should().Be(1);
        result.PageSize.Should().Be(4);
    }

    [Fact]
    public async Task ListAsync_Pagination_LastPageReturnsRemainder()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        for (var i = 0; i < 10; i++)
            SeedCacheEntry(db, provider, repoId, $"bp-{i}", $"Blueprint {i:00}");

        var svc = MakeService(db, objectStorageProvider: provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest(null, null, null, null, Page: 3, PageSize: 4));

        result.Items.Should().HaveCount(2);
        result.TotalCount.Should().Be(10);
    }

    [Fact]
    public async Task ListAsync_Pagination_EmptyPage_ReturnsEmpty()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "bp-1", "Blueprint 1");

        var svc = MakeService(db, objectStorageProvider: provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest(null, null, null, null, Page: 5, PageSize: 10));

        result.Items.Should().BeEmpty();
        result.TotalCount.Should().Be(1);
    }

    [Fact]
    public async Task ListAsync_UsesDefaultPageSizeFromOptions_WhenPageSizeNotProvided()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        for (var i = 0; i < 5; i++)
            SeedCacheEntry(db, provider, repoId, $"bp-{i}", $"Blueprint {i:00}");

        var opts = Options.Create(new BlueprintMarketplaceOptions { MarketplacePageSize = 3, KeepLastVersions = 5, RecentUpdatesDays = 30 });
        var svc = new BlueprintMarketplaceService(db, null!, null!, NoOpAudit(), Clock(), opts, provider, Substitute.For<Reeve.Application.Authorization.IAuthorizationService>(), Options.Create(new BlueprintsOptions()), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), indexes: new IndexesConfigFromRows(db), DeploymentCapabilities.All, new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], [], true));

        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest(null, null, null, null, Page: 1, PageSize: null));

        result.PageSize.Should().Be(3);
        result.Items.Should().HaveCount(3);
    }

    [Fact]
    public async Task GetInstallCountAsync_ExcludesSoftDeletedRows()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "motion-bp", "Motion Lights");

        SeedInstall(db, repoId, "motion-bp", "1.0.0", isDeleted: false);
        SeedInstall(db, repoId, "motion-bp", "1.1.0", isDeleted: false);
        SeedInstall(db, repoId, "motion-bp", "1.2.0", isDeleted: false);
        SeedInstall(db, repoId, "motion-bp", "0.9.0", isDeleted: true);
        SeedInstall(db, repoId, "motion-bp", "0.8.0", isDeleted: true);

        var svc = MakeService(db, objectStorageProvider: provider);
        var count = await svc.GetInstallCountAsync(repoId, "motion-bp");

        count.Should().Be(3);
    }

    [Fact]
    public async Task ListAsync_InstallCount_ExcludesSoftDeletedRows()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "motion-bp", "Motion Lights");

        SeedInstall(db, repoId, "motion-bp", "1.0.0", isDeleted: false);
        SeedInstall(db, repoId, "motion-bp", "0.9.0", isDeleted: true);

        var svc = MakeService(db, objectStorageProvider: provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest(null, null, null, null));

        result.Items.Should().ContainSingle(i => i.BlueprintSlug == "motion-bp" && i.InstallCount == 1);
    }

    [Fact]
    public async Task RecordInstallAsync_With6thInstall_SoftDeletesOldest()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "target-bp", "Target Blueprint");

        var now = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 5; i++)
        {
            SeedInstall(db, repoId, "target-bp", $"1.{i}.0",
                installedAt: now.AddDays(-5 + i));
        }

        db.BlueprintInstalls.Count(i => i.RepositoryId == repoId && i.BlueprintSlug == "target-bp" && !i.IsDeleted)
            .Should().Be(5);

        var opts = Options.Create(new BlueprintMarketplaceOptions { KeepLastVersions = 5, MarketplacePageSize = 30, RecentUpdatesDays = 30 });
        var svc = new BlueprintMarketplaceService(db, null!, null!, NoOpAudit(), Clock(now.AddDays(1)), opts, provider, Substitute.For<Reeve.Application.Authorization.IAuthorizationService>(), Options.Create(new BlueprintsOptions()), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), indexes: new IndexesConfigFromRows(db), DeploymentCapabilities.All, new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], [], true));

        await svc.RecordInstallAsync(repoId, "target-bp", "1.5.0", "{}", "{}", Installer);

        var activeCount = await db.BlueprintInstalls
            .CountAsync(i => i.RepositoryId == repoId && i.BlueprintSlug == "target-bp" && !i.IsDeleted);
        activeCount.Should().Be(5);

        var totalCount = await db.BlueprintInstalls
            .CountAsync(i => i.RepositoryId == repoId && i.BlueprintSlug == "target-bp");
        totalCount.Should().Be(6);

        var oldest = await db.BlueprintInstalls
            .Where(i => i.RepositoryId == repoId && i.BlueprintSlug == "target-bp" && i.Version == "1.0.0")
            .FirstOrDefaultAsync();
        oldest.Should().NotBeNull();
        oldest!.IsDeleted.Should().BeTrue("oldest install must be soft-deleted on 6th install");
        oldest.DeletedAtUtc.Should().NotBeNull("soft-delete should set DeletedAtUtc");
    }

    [Fact]
    public async Task RecordInstallAsync_With5OrFewerInstalls_NoSoftDeletion()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "target-bp", "Target Blueprint");

        for (var i = 0; i < 4; i++)
            SeedInstall(db, repoId, "target-bp", $"1.{i}.0");

        var svc = MakeService(db, objectStorageProvider: provider);
        await svc.RecordInstallAsync(repoId, "target-bp", "1.4.0", "{}", "{}", Installer);

        var activeCount = await db.BlueprintInstalls
            .CountAsync(i => i.RepositoryId == repoId && i.BlueprintSlug == "target-bp" && !i.IsDeleted);
        activeCount.Should().Be(5);

        var deletedCount = await db.BlueprintInstalls
            .CountAsync(i => i.RepositoryId == repoId && i.BlueprintSlug == "target-bp" && i.IsDeleted);
        deletedCount.Should().Be(0);
    }

    [Fact]
    public async Task RecordInstallAsync_PruningIsPerBlueprintSlug_NotAcrossBlueprintsInSameRepo()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "bp-a", "Blueprint A");
        SeedCacheEntry(db, provider, repoId, "bp-b", "Blueprint B");

        for (var i = 0; i < 5; i++)
        {
            SeedInstall(db, repoId, "bp-a", $"1.{i}.0");
            SeedInstall(db, repoId, "bp-b", $"1.{i}.0");
        }

        var svc = MakeService(db, objectStorageProvider: provider);
        await svc.RecordInstallAsync(repoId, "bp-a", "2.0.0", "{}", "{}", Installer);

        var bpAActive = await db.BlueprintInstalls.CountAsync(i => i.RepositoryId == repoId && i.BlueprintSlug == "bp-a" && !i.IsDeleted);
        bpAActive.Should().Be(5);
        var bpADeleted = await db.BlueprintInstalls.CountAsync(i => i.RepositoryId == repoId && i.BlueprintSlug == "bp-a" && i.IsDeleted);
        bpADeleted.Should().Be(1);

        var bpBActive = await db.BlueprintInstalls.CountAsync(i => i.RepositoryId == repoId && i.BlueprintSlug == "bp-b" && !i.IsDeleted);
        bpBActive.Should().Be(5);
        var bpBDeleted = await db.BlueprintInstalls.CountAsync(i => i.RepositoryId == repoId && i.BlueprintSlug == "bp-b" && i.IsDeleted);
        bpBDeleted.Should().Be(0);
    }

    [Fact]
    public async Task GetInstalledVersionsAsync_IncludesSoftDeletedRowsWithFlag()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "motion-bp", "Motion Lights", version: "2.0.0");
        SeedInstall(db, repoId, "motion-bp", "1.0.0", isDeleted: true);
        SeedInstall(db, repoId, "motion-bp", "1.5.0", isDeleted: false);

        var svc = MakeService(db, objectStorageProvider: provider);
        var versions = await svc.GetInstalledVersionsAsync(Installer, repoId, "motion-bp");

        var soft = versions.FirstOrDefault(v => v.Version == "1.0.0");
        soft.Should().NotBeNull();
        soft!.IsSoftDeleted.Should().BeTrue();

        var active = versions.FirstOrDefault(v => v.Version == "1.5.0");
        active.Should().NotBeNull();
        active!.IsSoftDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task GetInstalledVersionsAsync_CurrentCachedVersionIsMarkedCorrectly()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "motion-bp", "Motion Lights", version: "2.0.0");

        var svc = MakeService(db, objectStorageProvider: provider);
        var versions = await svc.GetInstalledVersionsAsync(Installer, repoId, "motion-bp");

        versions.Should().ContainSingle(v => v.Version == "2.0.0" && v.IsCurrentCached);
    }

    private static ReeveDbContext CreateTxTolerantDb()
    {
        var opts = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .UseDistinctTransactions()
            .Options;
        return new ReeveDbContext(opts);
    }

    private static WorkflowService MakeRealWorkflowService(ReeveDbContext db, ISystemClock clock)
    {
        var blocks = new WorkflowBlockRegistry([new Reeve.Infrastructure.Automations.Blocks.CSharpScriptBlockFactory()], [], true);
        return new(
            db,
            db.WorkflowStore(),
            WorkflowContextForTests.EditorInHostTransactionFor(db, blocks, clock),
            WorkflowContextForTests.CatalogOver(db, blocks),
            clock,
            blocks,
            new TriggerPluginRegistry([], []),
            Substitute.For<IAuditWriter>(),
            Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);
    }

    private static BlueprintMarketplaceService MakeServiceWithWorkflow(
        ReeveDbContext db,
        WorkflowService workflowService,
        ISystemClock clock,
        IObjectStorageProvider objectStorageProvider,
        Reeve.Application.Authorization.IAuthorizationService? authorization = null)
    {
        var opts = Options.Create(new BlueprintMarketplaceOptions
        {
            KeepLastVersions = 5,
            MarketplacePageSize = 30,
            RecentUpdatesDays = 30,
        });
        return new BlueprintMarketplaceService(db, workflowService,
            WorkflowContextForTests.DraftPublisherFor(db, new WorkflowBlockRegistry([new Reeve.Infrastructure.Automations.Blocks.CSharpScriptBlockFactory()], [], true)), NoOpAudit(), clock, opts,
            objectStorageProvider, authorization ?? Substitute.For<Reeve.Application.Authorization.IAuthorizationService>(), Options.Create(new BlueprintsOptions()), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), indexes: new IndexesConfigFromRows(db), DeploymentCapabilities.All, new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], [], true));
    }

    private static BlueprintInstall SeedPriorInstallWithSnapshot(
        ReeveDbContext db,
        IObjectStorageProvider provider,
        Guid repoId,
        string slug,
        string version,
        string contentSnapshotJson,
        string inputBindingsJson,
        DateTimeOffset installedAt,
        Guid? installedBy = null)
    {
        var install = new BlueprintInstall(
            Guid.NewGuid(), repoId, slug, version, installedAt, installedBy ?? Installer);
        db.BlueprintInstalls.Add(install);
        db.SaveChanges();

        var blob = JsonSerializer.Serialize(new
        {
            ContentSnapshotJson = contentSnapshotJson,
            InputBindingsJson = inputBindingsJson,
        });
        var storage = provider.ForCore("blueprint-marketplace");
        storage.PutBytesAsync(install.ObjectStorageKey, Encoding.UTF8.GetBytes(blob), options: null)
            .GetAwaiter().GetResult();
        return install;
    }

    private static string BuildSnapshotContentWithInput(string inputName)
    {
        var definitionJson = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { seconds = $"{{{{input.{inputName}}}}}" } },
            },
            edges = Array.Empty<object>(),
        });

        return JsonSerializer.Serialize(new
        {
            schemaVersion = "1",
            exportedAtUtc = "2026-05-01T00:00:00+00:00",
            name = "Rollback Target",
            description = (string?)null,
            definitionJson,
            inputs = new object[]
            {
                new
                {
                    name = inputName,
                    label = "Threshold",
                    required = true,
                    selector = new { type = "number" },
                },
            },
        });
    }

    [Fact]
    public async Task Rollback_reinstalls_with_recorded_bindings()
    {
        using var db = CreateTxTolerantDb();
        var provider = CreateObjectStorageProvider();
        var now = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = Clock(now);
        var repoId = SeedRepo(db);
        var userId = Installer;

        var contentSnapshot = BuildSnapshotContentWithInput("threshold");
        var recordedBindings = """{"threshold":42}""";
        SeedPriorInstallWithSnapshot(
            db, provider, repoId, "target-bp", "1.0.0",
            contentSnapshot, recordedBindings, installedAt: now.AddDays(-2));

        var workflowService = MakeRealWorkflowService(db, clock);
        var svc = MakeServiceWithWorkflow(db, workflowService, clock, provider);

        var response = await svc.RollbackAsync(userId, Guid.NewGuid(), repoId, "target-bp", "1.0.0");

        var version = await db.WorkflowStore().WorkflowVersions.AsNoTracking()
            .FirstAsync(v => v.WorkflowId == response.WorkflowId);
        version.DefinitionJson.Should().Contain("42",
            "rollback must route the recorded bindings through the install pipeline so the placeholder resolves");
        version.DefinitionJson.Should().NotContain("{{input.threshold}}",
            "the {{input.threshold}} placeholder must be substituted with the recorded binding, not left literal");
    }

    [Fact]
    public async Task Rollback_fails_loudly_when_content_snapshot_missing()
    {
        using var db = CreateTxTolerantDb();
        var provider = CreateObjectStorageProvider();
        var now = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = Clock(now);
        var repoId = SeedRepo(db);
        var userId = Installer;

        var priorInstall = new BlueprintInstall(
            Guid.NewGuid(), repoId, "target-bp", "1.0.0", now.AddDays(-2), userId);
        db.BlueprintInstalls.Add(priorInstall);
        db.SaveChanges();

        var installRowsBefore = await db.BlueprintInstalls.CountAsync();

        var workflowService = MakeRealWorkflowService(db, clock);
        var svc = MakeServiceWithWorkflow(db, workflowService, clock, provider);

        var act = async () => await svc.RollbackAsync(userId, Guid.NewGuid(), repoId, "target-bp", "1.0.0");

        await act.Should().ThrowAsync<BlueprintTamperedOrUnavailableException>();

        var installRowsAfter = await db.BlueprintInstalls.CountAsync();
        installRowsAfter.Should().Be(installRowsBefore,
            "a rollback that restored nothing must not persist a new install row");
        (await db.WorkflowStore().Workflows.CountAsync()).Should().Be(0,
            "no workflow must be created when the content snapshot is missing");
    }

    private static Reeve.Application.Authorization.IAuthorizationService ScriptingAllowed()
    {
        var authorization = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>([Reeve.Domain.Permissions.PermissionCodes.WorkflowsScripting]));
        return authorization;
    }

    private static string BuildSnapshotContentWithScriptNode()
    {
        var definitionJson = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
                new { id = "script", blockTypeId = "CSharpScript", position = new { x = 100, y = 0 }, configuration = new { Code = "return 1;" } },
            },
            edges = new[] { new { id = "e1", sourceNodeId = "start", targetNodeId = "script", mappings = new { } } },
        });
        return JsonSerializer.Serialize(new
        {
            schemaVersion = "1",
            exportedAtUtc = "2026-05-01T00:00:00+00:00",
            name = "Scripted Rollback Target",
            description = (string?)null,
            definitionJson,
        });
    }

    [Fact]
    public async Task Rollback_of_a_community_snapshot_with_a_script_node_is_refused_without_approval_and_applied_with_it()
    {
        using var db = CreateTxTolerantDb();
        var provider = CreateObjectStorageProvider();
        var now = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = Clock(now);
        var repoId = SeedRepo(db);
        SeedPriorInstallWithSnapshot(db, provider, repoId, "script-bp", "1.0.0",
            BuildSnapshotContentWithScriptNode(), "{}", installedAt: now.AddDays(-2));
        var svc = MakeServiceWithWorkflow(db, MakeRealWorkflowService(db, clock), clock, provider, ScriptingAllowed());

        var refused = async () => await svc.RollbackAsync(Installer, Guid.NewGuid(), repoId, "script-bp", "1.0.0");

        await refused.Should().ThrowAsync<BlueprintCSharpScriptApprovalRequiredException>();
        (await db.WorkflowStore().Workflows.CountAsync()).Should().Be(0, "a refused rollback creates no workflow");

        var response = await svc.RollbackAsync(
            Installer, Guid.NewGuid(), repoId, "script-bp", "1.0.0", approveScripts: true);

        (await db.WorkflowStore().Workflows.AnyAsync(w => w.Id == response.WorkflowId)).Should().BeTrue();
    }

    [Fact]
    public async Task Rollback_of_a_snapshot_with_a_script_node_is_refused_without_the_scripting_permission()
    {
        using var db = CreateTxTolerantDb();
        var provider = CreateObjectStorageProvider();
        var now = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = Clock(now);
        var repoId = SeedRepo(db);
        SeedPriorInstallWithSnapshot(db, provider, repoId, "script-bp", "1.0.0",
            BuildSnapshotContentWithScriptNode(), "{}", installedAt: now.AddDays(-2));
        var svc = MakeServiceWithWorkflow(db, MakeRealWorkflowService(db, clock), clock, provider);

        var act = async () => await svc.RollbackAsync(
            Installer, Guid.NewGuid(), repoId, "script-bp", "1.0.0", approveScripts: true);

        await act.Should().ThrowAsync<WorkflowScriptingPermissionException>();
        (await db.WorkflowStore().Workflows.CountAsync()).Should().Be(0);
    }

    private static string BuildSnapshotContentWhoseBlockTypeIsAnInput()
    {
        var definitionJson = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
                new { id = "chosen", blockTypeId = "{{input.kind}}", position = new { x = 100, y = 0 }, configuration = new { Code = "return 1;" } },
            },
            edges = new[] { new { id = "e1", sourceNodeId = "start", targetNodeId = "chosen", mappings = new { } } },
        });
        return JsonSerializer.Serialize(new
        {
            schemaVersion = "1",
            exportedAtUtc = "2026-05-01T00:00:00+00:00",
            name = "Kind Rollback Target",
            description = (string?)null,
            definitionJson,
            inputs = new object[]
            {
                new { name = "dev", label = "Device", required = false, selector = new { type = "device" } },
                new { name = "kind", label = "Kind", required = false, selector = new { type = "capability", deviceInputName = "dev" } },
            },
        });
    }

    [Fact]
    public async Task Rollback_of_a_community_snapshot_whose_input_resolves_a_block_type_to_a_script_needs_approval()
    {
        using var db = CreateTxTolerantDb();
        var provider = CreateObjectStorageProvider();
        var now = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = Clock(now);
        var repoId = SeedRepo(db);
        SeedPriorInstallWithSnapshot(db, provider, repoId, "kind-bp", "1.0.0",
            BuildSnapshotContentWhoseBlockTypeIsAnInput(), """{"kind":"CSharpScript"}""", installedAt: now.AddDays(-2));
        var svc = MakeServiceWithWorkflow(db, MakeRealWorkflowService(db, clock), clock, provider, ScriptingAllowed());

        var refused = async () => await svc.RollbackAsync(Installer, Guid.NewGuid(), repoId, "kind-bp", "1.0.0");

        (await refused.Should().ThrowAsync<BlueprintCSharpScriptApprovalRequiredException>())
            .Which.ScriptNodeIds.Should().Contain("chosen");
        (await db.WorkflowStore().Workflows.CountAsync()).Should().Be(0, "a refused rollback creates no workflow");
    }

    [Fact]
    public async Task Uninstall_by_blueprint_removes_only_the_callers_installations()
    {
        using var db = CreateDb();
        var repoId = SeedRepo(db);
        var caller = Guid.NewGuid();
        var other = Guid.NewGuid();
        var callerWorkflow = Guid.NewGuid();
        var otherWorkflow = Guid.NewGuid();
        db.BlueprintInstallations.Add(new BlueprintInstallation(Guid.NewGuid(), callerWorkflow, repoId, "bp", "1.0.0", null, DateTimeOffset.UtcNow, caller));
        db.BlueprintInstallations.Add(new BlueprintInstallation(Guid.NewGuid(), otherWorkflow, repoId, "bp", "1.0.0", null, DateTimeOffset.UtcNow, other));
        db.BlueprintInstalls.Add(new BlueprintInstall(Guid.NewGuid(), repoId, "bp", "1.0.0", DateTimeOffset.UtcNow, caller));
        db.BlueprintInstalls.Add(new BlueprintInstall(Guid.NewGuid(), repoId, "bp", "1.0.0", DateTimeOffset.UtcNow, other));
        db.SaveChanges();

        var result = await MakeService(db).UninstallAsync(caller, repoId, "bp", deleteWorkflow: false);

        result.RetainedWorkflowIds.Should().Equal(callerWorkflow);
        (await db.BlueprintInstallations.AsNoTracking().Select(i => i.InstalledByUserId).ToListAsync())
            .Should().Equal(other);
        (await db.BlueprintInstalls.AsNoTracking().Where(i => !i.IsDeleted).Select(i => i.InstalledByUserId).ToListAsync())
            .Should().Equal(other);
    }

    [Fact]
    public async Task Uninstall_by_blueprint_is_not_found_for_a_caller_who_has_not_installed_it()
    {
        using var db = CreateDb();
        var repoId = SeedRepo(db);
        var other = Guid.NewGuid();
        db.BlueprintInstallations.Add(new BlueprintInstallation(Guid.NewGuid(), Guid.NewGuid(), repoId, "bp", "1.0.0", null, DateTimeOffset.UtcNow, other));
        db.BlueprintInstalls.Add(new BlueprintInstall(Guid.NewGuid(), repoId, "bp", "1.0.0", DateTimeOffset.UtcNow, other));
        db.SaveChanges();

        var act = () => MakeService(db).UninstallAsync(Guid.NewGuid(), repoId, "bp", deleteWorkflow: false);

        await act.Should().ThrowAsync<BlueprintNotFoundException>();
        (await db.BlueprintInstallations.CountAsync()).Should().Be(1);
        (await db.BlueprintInstalls.CountAsync(i => !i.IsDeleted)).Should().Be(1);
    }

    [Fact]
    public async Task Installed_list_shows_only_the_callers_installs()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        var other = Guid.NewGuid();
        SeedCacheEntry(db, provider, repoId, "mine-bp", "Mine");
        SeedCacheEntry(db, provider, repoId, "theirs-bp", "Theirs");
        SeedInstallation(db, repoId, "mine-bp", "1.1.0");
        SeedInstallation(db, repoId, "mine-bp", "1.2.0", installedBy: other);
        SeedInstallation(db, repoId, "theirs-bp", "1.0.0", installedBy: other);
        SeedInstall(db, repoId, "mine-bp", "1.0.0", installedAt: DateTimeOffset.UtcNow.AddHours(-1));
        SeedInstall(db, repoId, "mine-bp", "1.1.0");
        SeedInstall(db, repoId, "mine-bp", "1.2.0", installedBy: other);
        SeedInstall(db, repoId, "theirs-bp", "1.0.0", installedBy: other);

        var installed = await MakeService(db, objectStorageProvider: provider).GetInstalledBlueprintsAsync(Installer);

        installed.Should().ContainSingle();
        var mine = installed.Single();
        mine.BlueprintSlug.Should().Be("mine-bp");
        mine.BlueprintName.Should().Be("Mine");
        mine.InstalledVersion.Should().Be("1.1.0");
        mine.InstalledByUserId.Should().Be(Installer);
        mine.InstallId.Should().NotBeNull();
        mine.PriorVersionCount.Should().Be(1);
        mine.LeftCatalogue.Should().BeFalse();
    }

    [Fact]
    public async Task Installed_list_shows_an_installation_that_has_no_install_history()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "inputs-bp", "Installed With Inputs");
        SeedInstallation(db, repoId, "inputs-bp", "1.0.0");

        var installed = await MakeService(db, objectStorageProvider: provider).GetInstalledBlueprintsAsync(Installer);

        var row = installed.Should().ContainSingle().Subject;
        row.BlueprintName.Should().Be("Installed With Inputs");
        row.InstalledVersion.Should().Be("1.0.0");
        row.InstallId.Should().BeNull();
        row.PriorVersionCount.Should().Be(0);
        row.RepositoryName.Should().NotBeNull();
        row.LeftCatalogue.Should().BeFalse();
    }

    [Fact]
    public async Task Installed_list_keeps_an_installation_whose_repository_was_removed_and_it_can_be_uninstalled()
    {
        using var db = CreateDb();
        var removedRepoId = Guid.NewGuid();
        SeedInstallation(db, removedRepoId, "orphan-bp", "2.0.0");
        var service = MakeService(db);

        var row = (await service.GetInstalledBlueprintsAsync(Installer)).Should().ContainSingle().Subject;
        row.RepositoryId.Should().Be(removedRepoId);
        row.RepositoryName.Should().BeNull();
        row.BlueprintName.Should().Be("orphan-bp");
        row.InstalledVersion.Should().Be("2.0.0");
        row.LeftCatalogue.Should().BeTrue();

        await service.UninstallAsync(Installer, removedRepoId, "orphan-bp", deleteWorkflow: false);

        (await service.GetInstalledBlueprintsAsync(Installer)).Should().BeEmpty();
        (await db.BlueprintInstallations.CountAsync()).Should().Be(0);
    }

    private static void SeedInstallation(ReeveDbContext db, Guid repoId, string slug, string version, Guid? installedBy = null)
    {
        db.BlueprintInstallations.Add(new BlueprintInstallation(
            Guid.NewGuid(), Guid.NewGuid(), repoId, slug, version, null, DateTimeOffset.UtcNow, installedBy ?? Installer));
        db.SaveChanges();
    }

    [Fact]
    public async Task Versions_list_only_the_callers_install_history()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "motion-bp", "Motion Lights", version: "2.0.0");
        SeedInstall(db, repoId, "motion-bp", "1.0.0");
        SeedInstall(db, repoId, "motion-bp", "1.5.0", installedBy: Guid.NewGuid());

        var versions = await MakeService(db, objectStorageProvider: provider).GetInstalledVersionsAsync(Installer, repoId, "motion-bp");

        versions.Select(v => v.Version).Should().BeEquivalentTo("2.0.0", "1.0.0");
    }

    [Fact]
    public async Task Rollback_to_a_version_only_another_user_installed_is_refused()
    {
        using var db = CreateTxTolerantDb();
        var provider = CreateObjectStorageProvider();
        var now = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = Clock(now);
        var repoId = SeedRepo(db);
        var other = Guid.NewGuid();
        SeedPriorInstallWithSnapshot(db, provider, repoId, "target-bp", "1.0.0",
            BuildSnapshotContentWithInput("threshold"), """{"threshold":42}""", installedAt: now.AddDays(-2), installedBy: other);
        var svc = MakeServiceWithWorkflow(db, MakeRealWorkflowService(db, clock), clock, provider);

        var refused = async () => await svc.RollbackAsync(Installer, Guid.NewGuid(), repoId, "target-bp", "1.0.0");

        await refused.Should().ThrowAsync<InvalidOperationException>();
        (await db.WorkflowStore().Workflows.CountAsync()).Should().Be(0, "a refused rollback creates no workflow");

        var response = await svc.RollbackAsync(other, Guid.NewGuid(), repoId, "target-bp", "1.0.0");

        (await db.WorkflowStore().Workflows.AnyAsync(w => w.Id == response.WorkflowId)).Should().BeTrue();
    }

    [Fact]
    public async Task Pruning_counts_each_users_installs_separately()
    {
        using var db = CreateDb();
        var provider = CreateObjectStorageProvider();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "target-bp", "Target Blueprint");
        var other = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 5; i++)
            SeedInstall(db, repoId, "target-bp", $"1.{i}.0", installedAt: now.AddDays(-10 + i), installedBy: other);
        for (var i = 0; i < 4; i++)
            SeedInstall(db, repoId, "target-bp", $"2.{i}.0", installedAt: now.AddDays(-5 + i));

        var svc = MakeService(db, objectStorageProvider: provider);
        await svc.RecordInstallAsync(repoId, "target-bp", "2.4.0", "{}", "{}", Installer);

        (await db.BlueprintInstalls.CountAsync(i => i.IsDeleted)).Should().Be(0,
            "five installs of the caller and five of another user are each within the kept five");

        await svc.RecordInstallAsync(repoId, "target-bp", "2.5.0", "{}", "{}", Installer);

        (await db.BlueprintInstalls.Where(i => i.IsDeleted).Select(i => new { i.InstalledByUserId, i.Version }).ToListAsync())
            .Should().ContainSingle().Which.Should().Be(new { InstalledByUserId = Installer, Version = "2.0.0" });
    }
}
