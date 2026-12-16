using System.Text;
using Reeve.Infrastructure.Configuration.Managed;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.ObjectStorage;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintCacheObjectStorageTests
{
    private static ReeveDbContext CreateDb()
    {
        var opts = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new ReeveDbContext(opts);
    }

    private static ISystemClock Clock(DateTimeOffset? now = null)
    {
        var c = Substitute.For<ISystemClock>();
        c.UtcNow.Returns(now ?? new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero));
        return c;
    }

    private static IAuditWriter NoOpAudit()
    {
        var a = Substitute.For<IAuditWriter>();
        a.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        return a;
    }

    private static (ObjectStorageProvider provider, InMemoryObjectStorageBackend backend) CreateStoragePair()
    {
        var backend = new InMemoryObjectStorageBackend();
        var provider = TestObjectStorageHelpers.CreateProvider(backend);
        return (provider, backend);
    }

    private static BlueprintMarketplaceService CreateService(
        ReeveDbContext db,
        IObjectStorageProvider provider,
        ISystemClock? clock = null,
        int keepLastVersions = 5)
    {
        var opts = Options.Create(new BlueprintMarketplaceOptions
        {
            KeepLastVersions = keepLastVersions,
            MarketplacePageSize = 30,
            RecentUpdatesDays = 30,
        });
        return new BlueprintMarketplaceService(db, null!, null!, NoOpAudit(), clock ?? Clock(), opts, provider,
            Substitute.For<Reeve.Application.Authorization.IAuthorizationService>(), Options.Create(new BlueprintsOptions()), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), indexes: new IndexesConfigFromRows(db), DeploymentCapabilities.All, new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], [], true));
    }

    private static Guid SeedRepo(ReeveDbContext db)
    {
        var repoId = Guid.NewGuid();
        db.BlueprintRepositories.Add(new BlueprintRepository(
            repoId, $"Repo-{repoId:N}", "https://github.com/owner/repo", "main", "/",
            null, true, BlueprintTrustLevel.Community,
            Guid.NewGuid(), DateTimeOffset.UtcNow));
        db.SaveChanges();
        return repoId;
    }

    private static BlueprintCacheEntry SeedCacheEntry(
        ReeveDbContext db,
        IObjectStorageProvider provider,
        Guid repoId,
        string blueprintId,
        string name,
        string? description = null,
        string? category = null,
        string[]? tags = null,
        string version = "1.0.0",
        string? contentJson = null)
    {
        var manifest = new Dictionary<string, object?>
        {
            ["id"] = blueprintId,
            ["name"] = name,
            ["version"] = version,
            ["file"] = $"{blueprintId}.json",
            ["checksum"] = "sha256-test",
            ["tags"] = tags ?? [],
            ["minPlatformVersion"] = null,
            ["author"] = "Test Author",
            ["description"] = description ?? $"Description for {name}",
        };
        if (category is not null)
            manifest["category"] = category;

        var entry = new BlueprintCacheEntry(
            Guid.NewGuid(), repoId, blueprintId, version,
            "sha256-test", false, DateTimeOffset.UtcNow);
        db.BlueprintCacheEntries.Add(entry);
        db.SaveChanges();

        var cacheStorage = provider.ForCore("blueprint-cache");
        cacheStorage.PutBytesAsync(entry.ManifestKey,
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest)), options: null).GetAwaiter().GetResult();
        var effectiveContent = contentJson ?? """{"schemaVersion":"1","exportedAtUtc":"2026-05-01T00:00:00+00:00","name":"x","description":null,"definitionJson":"{\"nodes\":[],\"connections\":[]}"}""";
        cacheStorage.PutBytesAsync(entry.ContentKey,
            Encoding.UTF8.GetBytes(effectiveContent), options: null).GetAwaiter().GetResult();
        return entry;
    }

    [Fact]
    public void BlueprintCacheEntry_ManifestKey_And_ContentKey_HaveExpectedFormat()
    {
        var repoId = Guid.NewGuid();
        var blueprintId = "motion-lights";
        var entry = new BlueprintCacheEntry(
            Guid.NewGuid(), repoId, blueprintId, "1.0.0",
            "sha256-test", false, DateTimeOffset.UtcNow);

        entry.ManifestKey.Should().Be($"{repoId}/{blueprintId}/manifest");
        entry.ContentKey.Should().Be($"{repoId}/{blueprintId}/content");
    }

    [Fact]
    public void BlueprintInstall_ObjectStorageKey_HasExpectedFormat()
    {
        var repoId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var install = new BlueprintInstall(
            id, repoId, "motion-lights", "1.0.0",
            DateTimeOffset.UtcNow, Guid.NewGuid());

        install.ObjectStorageKey.Should().Be($"{repoId}/motion-lights/{id}");
    }

    [Fact]
    public async Task RecordInstallAsync_WritesSnapshotBlob_ToMarketplaceStorage()
    {
        using var db = CreateDb();
        var (provider, backend) = CreateStoragePair();
        var repoId = SeedRepo(db);
        var svc = CreateService(db, provider);

        var contentSnapshot = """{"schemaVersion":"1","name":"Motion Lights"}""";
        var inputBindings = """{"brightness":80}""";
        var userId = Guid.NewGuid();

        await svc.RecordInstallAsync(repoId, "motion-lights", "1.0.0",
            contentSnapshot, inputBindings, userId);

        var installRow = await db.BlueprintInstalls.SingleAsync();
        installRow.RepositoryId.Should().Be(repoId);
        installRow.BlueprintSlug.Should().Be("motion-lights");
        installRow.Version.Should().Be("1.0.0");

        var expectedKey = installRow.ObjectStorageKey;
        var rawPayload = backend.GetRawPayload("core:blueprint-marketplace", expectedKey);
        rawPayload.Should().NotBeNull("snapshot blob must be written to core:blueprint-marketplace");

        var json = Encoding.UTF8.GetString(rawPayload!);
        json.Should().Contain("Motion Lights", "snapshot JSON must contain the content snapshot");
        json.Should().Contain("brightness", "snapshot JSON must contain the input bindings");
    }

    [Fact]
    public async Task RecordInstallAsync_Blob_IsNotSensitive()
    {
        using var db = CreateDb();
        var (provider, backend) = CreateStoragePair();
        var repoId = SeedRepo(db);
        var svc = CreateService(db, provider);

        await svc.RecordInstallAsync(repoId, "bp-public", "1.0.0",
            """{"schemaVersion":"1","name":"Public BP"}""", "{}", Guid.NewGuid());

        var installRow = await db.BlueprintInstalls.SingleAsync();
        var isSensitive = backend.GetSensitiveFlag("core:blueprint-marketplace", installRow.ObjectStorageKey);
        isSensitive.Should().Be(false,
            "blueprint content is public — blobs must not be marked sensitive (non-sensitive constraint)");
    }

    [Fact]
    public async Task ListAsync_ReadsManifestBlob_And_ProjectsNameDescriptionTagsCategory()
    {
        using var db = CreateDb();
        var (provider, _) = CreateStoragePair();
        var repoId = SeedRepo(db);
        SeedCacheEntry(db, provider, repoId, "lighting-bp", "Motion Lights",
            description: "Turns on lights based on motion",
            category: "Lighting",
            tags: ["motion", "automation"]);

        var svc = CreateService(db, provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest(null, null, null, null));

        result.Items.Should().ContainSingle();
        var item = result.Items.First();
        item.Name.Should().Be("Motion Lights");
        item.Description.Should().Be("Turns on lights based on motion");
        item.Category.Should().Be("Lighting");
        item.Tags.Should().Contain("motion").And.Contain("automation");
    }

    [Fact]
    public async Task ListAsync_MissingManifestBlob_ReturnsEmptyList_NotError()
    {
        using var db = CreateDb();
        var (provider, _) = CreateStoragePair();
        var repoId = SeedRepo(db);

        var entry = new BlueprintCacheEntry(
            Guid.NewGuid(), repoId, "orphan-bp", "1.0.0",
            "sha256-orphan", false, DateTimeOffset.UtcNow);
        db.BlueprintCacheEntries.Add(entry);
        db.SaveChanges();

        var svc = CreateService(db, provider);
        var result = await svc.ListAsync(new BlueprintMarketplaceListRequest(null, null, null, null));

        result.Items.Should().BeEmpty(
            "entries with missing manifest blobs must be silently skipped, not cause exceptions");
        result.TotalCount.Should().Be(0,
            "TotalCount is computed from successfully projected items; entries skipped due to missing blobs do not contribute");
    }

    [Fact]
    public async Task RecordInstallAsync_SecondInstall_WritesDistinctKeyForEachInstall()
    {
        using var db = CreateDb();
        var (provider, backend) = CreateStoragePair();
        var repoId = SeedRepo(db);
        var svc = CreateService(db, provider);

        await svc.RecordInstallAsync(repoId, "motion-bp", "1.0.0",
            """{"schemaVersion":"1","name":"v1"}""", "{}", Guid.NewGuid());
        await svc.RecordInstallAsync(repoId, "motion-bp", "2.0.0",
            """{"schemaVersion":"1","name":"v2"}""", "{}", Guid.NewGuid());

        var installs = await db.BlueprintInstalls.ToListAsync();
        installs.Should().HaveCount(2);

        var key1 = installs[0].ObjectStorageKey;
        var key2 = installs[1].ObjectStorageKey;
        key1.Should().NotBe(key2, "each install must have a unique object storage key");

        backend.GetRawPayload("core:blueprint-marketplace", key1).Should().NotBeNull();
        backend.GetRawPayload("core:blueprint-marketplace", key2).Should().NotBeNull();
    }

    [Fact]
    public async Task BlueprintCacheEntry_ContentBlob_IsReadable_After_SeedCacheEntry()
    {
        using var db = CreateDb();
        var (provider, backend) = CreateStoragePair();
        var repoId = SeedRepo(db);
        var expectedContent = """{"schemaVersion":"1","exportedAtUtc":"2026-05-01T00:00:00+00:00","name":"test","description":null,"definitionJson":"{\"nodes\":[],\"connections\":[]}"}""";
        var entry = SeedCacheEntry(db, provider, repoId, "test-bp", "Test BP", contentJson: expectedContent);

        var cacheStorage = provider.ForCore("blueprint-cache");
        var contentBytes = await cacheStorage.GetBytesAsync(entry.ContentKey);
        contentBytes.Should().NotBeNull("content blob must be written to core:blueprint-cache");
        var content = Encoding.UTF8.GetString(contentBytes!);
        content.Should().Be(expectedContent);
    }
}
