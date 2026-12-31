using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.ObjectStorage;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintWithdrawalTests : IDisposable
{
    private const string Slug = "motion-lights";
    private const string IndexedUrl = "https://github.com/acme/blueprints";

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    private readonly WorkflowDbContext workflowDb;
    private readonly ObjectStorageProvider storage = TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend());
    private readonly Guid userId = Guid.NewGuid();
    private readonly ResourceIndex index;

    public BlueprintWithdrawalTests()
    {
        index = new ResourceIndex(Guid.NewGuid(), "Acme", "https://index.example.com/index.json", "main", 10, null, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(index);
        db.SaveChanges();
        workflowDb = WorkflowContextForTests.SharingStoreWith(db);
    }

    public void Dispose()
    {
        db.Dispose();
        workflowDb.Dispose();
    }

    [Theory]
    [InlineData("gitlab", IndexedUrl, "2.0.0")]
    [InlineData("gitlab", IndexedUrl, null)]
    [InlineData(null, null, "v2.0.0")]
    [InlineData(null, null, null)]
    public async Task A_withdrawn_newer_version_is_no_update_anywhere(string? source, string? repo, string? version)
    {
        var repository = await SeedRepositoryAsync(IndexedUrl, index.Id);
        await InstallAsync(repository, "1.0.0");
        await ListInIndexAsync(source, repo, version);

        (await Records().CheckForUpdatesAsync(userId, CancellationToken.None)).Should().BeEmpty();
        var summary = (await Catalog().ListAsync(null, null, null, null, userId, CancellationToken.None))
            .Should().ContainSingle().Subject;
        summary.UpdateAvailable.Should().BeFalse();
        summary.Yanked.Should().BeTrue();
        var details = await Catalog().GetDetailsAsync(repository.Id, Slug, userId, CancellationToken.None);
        details.UpdateAvailable.Should().BeFalse();
        details.Yanked.Should().BeTrue();
        details.InstalledYanked.Should().Be(version is null);
        (await Marketplace().GetDetailAsync(repository.Id, Slug)).Yanked.Should().BeTrue();
    }

    [Fact]
    public async Task A_withdrawn_installed_version_is_labelled_and_a_newer_one_is_still_offered()
    {
        var repository = await SeedRepositoryAsync(IndexedUrl, index.Id);
        await InstallAsync(repository, "1.0.0");
        await ListInIndexAsync("gitlab", IndexedUrl, "1.0.0");
        db.BlueprintInstalls.Add(new BlueprintInstall(Guid.NewGuid(), repository.Id, Slug, "1.0.0", DateTimeOffset.UnixEpoch, userId));
        await db.SaveChangesAsync();

        (await Records().CheckForUpdatesAsync(userId, CancellationToken.None)).Should().ContainSingle()
            .Which.LatestVersion.Should().Be("2.0.0");
        (await Marketplace().GetInstalledBlueprintsAsync(userId)).Should().ContainSingle()
            .Which.InstalledYankedVersions.Should().Equal("1.0.0");
        (await Marketplace().GetInstalledVersionsAsync(userId, repository.Id, Slug))
            .Select(v => (v.Version, v.Yanked))
            .Should().BeEquivalentTo([("2.0.0", false), ("1.0.0", true)]);
    }

    [Fact]
    public async Task A_withdrawn_version_of_an_older_installation_is_still_listed()
    {
        var repository = await SeedRepositoryAsync(IndexedUrl, index.Id);
        await InstallAsync(repository, "1.0.0");
        await InstallAsync(repository, "2.0.0", DateTimeOffset.UnixEpoch.AddDays(1));
        await ListInIndexAsync("gitlab", IndexedUrl, "1.0.0");

        var row = (await Marketplace().GetInstalledBlueprintsAsync(userId)).Should().ContainSingle().Subject;

        row.InstalledVersion.Should().Be("2.0.0");
        row.InstalledYankedVersions.Should().Equal("1.0.0");
    }

    [Fact]
    public async Task Of_two_blueprints_of_one_name_only_the_one_from_the_indexed_source_is_withdrawn()
    {
        var indexed = await SeedRepositoryAsync(IndexedUrl, index.Id);
        var own = await SeedRepositoryAsync("https://github.com/me/blueprints", ownerIndexId: null);
        await ListInIndexAsync("gitlab", IndexedUrl, "2.0.0");

        var cards = (await Marketplace().ListAsync(new BlueprintMarketplaceListRequest(null, null, null, null)))
            .Items.ToDictionary(c => c.RepositoryId);

        cards[indexed.Id].Yanked.Should().BeTrue();
        cards[indexed.Id].Origin.Should().Be("index:Acme");
        cards[own.Id].Yanked.Should().BeFalse();
        cards[own.Id].Origin.Should().Be("standalone");
    }

    [Fact]
    public async Task A_withdrawal_without_a_source_leaves_an_adopted_repository_alone()
    {
        var repository = await SeedRepositoryAsync(IndexedUrl, ownerIndexId: null);
        repository.SetOwnerIndex(index.Id, adopted: true);
        await InstallAsync(repository, "1.0.0");
        await ListInIndexAsync(null, null, null);

        (await Records().CheckForUpdatesAsync(userId, CancellationToken.None)).Should().ContainSingle()
            .Which.LatestVersion.Should().Be("2.0.0");
        var summary = (await Catalog().ListAsync(null, null, null, null, userId, CancellationToken.None))
            .Should().ContainSingle().Subject;
        summary.Yanked.Should().BeFalse();
        summary.UpdateAvailable.Should().BeTrue();
    }

    private BlueprintInstallationRecords Records() => new(db, workflowDb, Substitute.For<IAuditWriter>());

    private static ISystemClock Clock()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero));
        return clock;
    }

    private BlueprintCatalogQueries Catalog() => new(
        db, new BlueprintCacheBlobs(storage), new BlueprintScriptGate(null!, null!, null!, Blocks()));

    private static WorkflowBlockRegistry Blocks() => new([], [], true);

    private BlueprintMarketplaceService Marketplace() => new(
        db, null!, Substitute.For<IAuditWriter>(), Clock(),
        Options.Create(new BlueprintMarketplaceOptions { KeepLastVersions = 5, MarketplacePageSize = 30, RecentUpdatesDays = 30 }),
        storage, new IndexesConfigFromRows(db));

    private async Task<BlueprintRepository> SeedRepositoryAsync(string url, Guid? ownerIndexId)
    {
        var repository = new BlueprintRepository(Guid.NewGuid(), url, url, "main", "/", null, true, BlueprintTrustLevel.Community,
            Guid.NewGuid(), DateTimeOffset.UnixEpoch, ownerIndexId: ownerIndexId);
        db.BlueprintRepositories.Add(repository);
        var entry = new BlueprintCacheEntry(Guid.NewGuid(), repository.Id, Slug, "2.0.0", "sha256:x", false, DateTimeOffset.UnixEpoch);
        db.BlueprintCacheEntries.Add(entry);
        await db.SaveChangesAsync();

        var cache = storage.ForCore("blueprint-cache");
        var manifest = JsonSerializer.Serialize(new { id = Slug, name = "Motion lights", version = "2.0.0", file = "a.json", checksum = "sha256:x" });
        await cache.PutBytesAsync(entry.ManifestKey, Encoding.UTF8.GetBytes(manifest), options: null);
        await cache.PutBytesAsync(entry.ContentKey, "{}"u8.ToArray(), options: null);
        return repository;
    }

    private async Task InstallAsync(BlueprintRepository repository, string version, DateTimeOffset? installedAtUtc = null)
    {
        db.BlueprintInstallations.Add(new BlueprintInstallation(
            Guid.NewGuid(), Guid.NewGuid(), repository.Id, Slug, version, null, installedAtUtc ?? DateTimeOffset.UnixEpoch, userId));
        await db.SaveChangesAsync();
    }

    private async Task ListInIndexAsync(string? source, string? repo, string? version)
    {
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), index.Id, "blueprint", Slug, source, repo,
            null, version, null, true, null, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
    }
}
