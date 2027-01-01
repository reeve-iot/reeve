using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Application.Versioning;
using Reeve.Application.Widgets;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Reeve.Infrastructure.Widgets;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Infrastructure.Tests.Widgets;

public sealed class WidgetWithdrawalTests : IDisposable
{
    private const string WidgetId = "clock";
    private const string IndexedUrl = "ghcr.io/acme/clock";

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    private readonly ObjectStorageProvider storage = TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend());
    private readonly ResourceIndex index;

    public WidgetWithdrawalTests()
    {
        index = new ResourceIndex(Guid.NewGuid(), "Acme", "https://index.example.com/index.json", "main", 10, null, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(index);
        db.SaveChanges();
    }

    public void Dispose() => db.Dispose();

    [Theory]
    [InlineData("oci", IndexedUrl + ":2.0.0", "2.0.0")]
    [InlineData("oci", IndexedUrl + ":2.0.0", null)]
    [InlineData(null, null, "v2.0.0")]
    [InlineData(null, null, null)]
    public async Task A_withdrawn_newer_version_is_no_update_anywhere(string? source, string? reference, string? version)
    {
        var repository = await SeedRepositoryAsync(IndexedUrl, "clock", index.Id);
        var installation = await InstallAsync(repository, "1.0.0");
        await ListInIndexAsync(source, reference, version, yanked: true);

        (await Repositories().CheckForUpdatesAsync()).Should().BeEmpty();
        (await Repositories().ListWidgetsAsync(null, null, null, null)).Should().ContainSingle()
            .Which.UpdateAvailable.Should().BeFalse();
        var details = await Repositories().GetWidgetDetailsAsync(repository.Id, WidgetId);
        details.UpdateAvailable.Should().BeFalse();
        details.Yanked.Should().BeTrue();
        details.InstalledYanked.Should().Be(version is null);
        var card = (await Gallery().ListAsync(Filter)).Items.Should().ContainSingle().Subject;
        card.UpdateAvailable.Should().BeFalse();
        card.Yanked.Should().BeTrue();
        (await Gallery().GetDetailAsync(repository.Id, WidgetId)).UpdateAvailable.Should().BeFalse();
        var check = await Gallery().CheckForUpdatesAsync(installation.Id);
        check.HasUpdate.Should().BeFalse();
        check.LatestYanked.Should().BeTrue();
    }

    [Fact]
    public async Task A_withdrawn_installed_version_is_labelled_and_a_newer_one_is_still_offered()
    {
        var repository = await SeedRepositoryAsync(IndexedUrl, "clock", index.Id);
        await InstallAsync(repository, "1.0.0");
        await ListInIndexAsync("oci", IndexedUrl + ":1.0.0", "1.0.0", yanked: true);

        (await Repositories().CheckForUpdatesAsync()).Should().ContainSingle()
            .Which.LatestVersion.Should().Be("2.0.0");
        (await Gallery().GetInstalledAsync()).Should().ContainSingle()
            .Which.InstalledYanked.Should().BeTrue();
        var detail = await Gallery().GetDetailAsync(repository.Id, WidgetId);
        detail.InstalledYanked.Should().BeTrue();
        detail.Yanked.Should().BeFalse();
    }

    [Fact]
    public async Task Of_two_widgets_of_one_name_only_the_one_from_the_indexed_source_is_withdrawn()
    {
        var indexed = await SeedRepositoryAsync(IndexedUrl, "clock", index.Id);
        var own = await SeedRepositoryAsync("ghcr.io/me/clock", "My clock", ownerIndexId: null);
        await InstallAsync(indexed, "1.0.0");
        await InstallAsync(own, "1.0.0");
        await ListInIndexAsync("oci", IndexedUrl + ":2.0.0", "2.0.0", yanked: true);

        var cards = (await Gallery().ListAsync(Filter)).Items.ToDictionary(c => c.RepositoryId);

        cards[indexed.Id].Yanked.Should().BeTrue();
        cards[indexed.Id].UpdateAvailable.Should().BeFalse();
        cards[indexed.Id].Origin.Should().Be("index:Acme");
        cards[own.Id].Yanked.Should().BeFalse();
        cards[own.Id].UpdateAvailable.Should().BeTrue();
        cards[own.Id].Origin.Should().Be("standalone");
        (await Repositories().CheckForUpdatesAsync()).Should().ContainSingle()
            .Which.RepositoryId.Should().Be(own.Id);
    }

    [Fact]
    public async Task A_withdrawal_without_a_source_leaves_an_adopted_repository_alone()
    {
        var repository = await SeedRepositoryAsync(IndexedUrl, "clock", ownerIndexId: null);
        repository.SetOwnerIndex(index.Id, adopted: true);
        await InstallAsync(repository, "1.0.0");
        await ListInIndexAsync(null, null, null, yanked: true);

        (await Repositories().CheckForUpdatesAsync()).Should().ContainSingle()
            .Which.LatestVersion.Should().Be("2.0.0");
        var card = (await Gallery().ListAsync(Filter)).Items.Should().ContainSingle().Subject;
        card.Yanked.Should().BeFalse();
        card.UpdateAvailable.Should().BeTrue();
    }

    private static WidgetGalleryFilterDto Filter => new(null, null, null, null, 1, 30);

    private WidgetGalleryService Gallery() => new(
        db, Options.Create(new WidgetGalleryOptions { GalleryPageSize = 30, PreviewSessionTtlMinutes = 15 }), storage,
        new AppVersion(), indexes: new IndexesConfigFromRows(db), host: Reeve.Application.Versioning.HostRuntimeVersion.Current);

    private WidgetRepositoryService Repositories() => new(
        db, auditWriter: null!, clock: null!, httpClientFactory: null!, objectStorageProvider: storage,
        hostPolicy: null!, credentialStore: null!, ociClient: null!, ssrfGuard: null!, blockedEgressRecorder: null!,
        indexesConfig: null!, capabilities: null!, repositorySyncs: null!, host: Reeve.Application.Versioning.HostRuntimeVersion.Current);

    private async Task<WidgetRepository> SeedRepositoryAsync(string url, string name, Guid? ownerIndexId)
    {
        var repository = new WidgetRepository(Guid.NewGuid(), name, url, "main", "/", null, true, WidgetTrustLevel.Community,
            Guid.NewGuid(), DateTimeOffset.UnixEpoch, provider: WidgetRepositoryProvider.Oci, ownerIndexId: ownerIndexId);
        db.WidgetRepositories.Add(repository);
        var entry = new WidgetCacheEntry(Guid.NewGuid(), repository.Id, WidgetId, "2.0.0", "sha256:aa", false, DateTimeOffset.UnixEpoch);
        db.WidgetCacheEntries.Add(entry);
        await db.SaveChangesAsync();

        var manifest = JsonSerializer.Serialize(new WidgetManifestEntry(
            Id: WidgetId, Name: "Clock", Version: "2.0.0", ManifestFile: "widget.json", BundleFiles: ["widget.js"], Checksum: "sha256:aa"));
        var widgets = storage.ForCore("widgets");
        await widgets.PutBytesAsync(entry.ManifestKey, Encoding.UTF8.GetBytes(manifest), options: null);
        await widgets.PutBytesAsync(entry.ContentKey, "{}"u8.ToArray(), options: null);
        return repository;
    }

    private async Task<WidgetInstallation> InstallAsync(WidgetRepository repository, string version)
    {
        var installation = new WidgetInstallation(
            Guid.NewGuid(), repository.Id, WidgetId, version, null, DateTimeOffset.UnixEpoch, Guid.NewGuid());
        db.WidgetInstallations.Add(installation);
        await db.SaveChangesAsync();
        return installation;
    }

    private async Task ListInIndexAsync(string? source, string? reference, string? version, bool yanked)
    {
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), index.Id, "widget", WidgetId, source, null,
            reference, version, null, yanked, null, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
    }

    private sealed class AppVersion : IAppVersionProvider
    {
        public string InformationalVersion => "1.0.0";
        public SemVer Version => SemVer.TryParse("1.0.0", out var version) ? version : default;
    }
}
