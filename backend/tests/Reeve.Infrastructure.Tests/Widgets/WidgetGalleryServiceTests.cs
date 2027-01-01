using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Reeve.Application.Widgets;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Reeve.Infrastructure.Widgets;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Tests.Widgets;

public sealed class WidgetGalleryServiceTests : IDisposable
{
    private readonly string dbName = Guid.NewGuid().ToString();
    private readonly ReeveDbContext db;
    private readonly WidgetGalleryService service;
    private readonly ObjectStorageProvider storageProvider;
    private readonly WidgetGalleryOptions defaultOptions = new()
    {
        GalleryPageSize = 30,
        PreviewSessionTtlMinutes = 15,
    };

    public WidgetGalleryServiceTests()
    {
        var dbOptions = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        db = new ReeveDbContext(dbOptions);
        storageProvider = TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend());
        service = new WidgetGalleryService(db, Options.Create(defaultOptions), storageProvider, new FakeAppVersion("1.0.0"), indexes: new IndexesConfigFromRows(db), host: Sdk150());
    }

    private static Reeve.Application.Versioning.HostRuntimeVersion Sdk150()
    {
        Reeve.PluginPackaging.SemVer.TryParse("1.5.0", out var sdk).Should().BeTrue();
        return new Reeve.Application.Versioning.HostRuntimeVersion(Environment.Version.Major) { SdkVersion = sdk };
    }

    private async Task<Guid> SeedFloorAsync(string floor, string? installedVersion = null)
    {
        var (repoId, _) = await SeedRepoAndEntriesAsync(new[] { ("clock", "Clock", "2.0.0") });
        var entry = await db.WidgetCacheEntries.SingleAsync(e => e.RepositoryId == repoId);
        await storageProvider.ForCore("widgets").PutBytesAsync(
            entry.ContentKey, Encoding.UTF8.GetBytes($$"""{"id":"clock","minSdkVersion":"{{floor}}"}"""));
        if (installedVersion is not null)
        {
            var installation = new WidgetInstallation(
                Guid.NewGuid(), repoId, "clock", installedVersion, null, DateTimeOffset.UtcNow, Guid.NewGuid());
            db.WidgetInstallations.Add(installation);
            await db.SaveChangesAsync();
            await storageProvider.ForCore("widgets").PutBytesAsync(
                WidgetInstallation.InstallationContentKey(installation.Id),
                Encoding.UTF8.GetBytes($$"""{"id":"clock","minSdkVersion":"{{floor}}"}"""));
            await storageProvider.ForCore("widgets").PutBytesAsync(
                WidgetInstallation.InstallationManifestKey(installation.Id),
                Encoding.UTF8.GetBytes("""{"id":"clock","name":"Clock"}"""));
        }

        return repoId;
    }

    [Fact]
    public async Task ListAsync_shows_a_widget_the_sdk_does_not_meet_as_not_compatible_with_the_reason()
    {
        var repoId = await SeedFloorAsync("1.6.0", installedVersion: "1.0.0");

        var incompatible = await service.ListAsync(new WidgetGalleryFilterDto(null, null, "needs-update", null, 1, 30));
        var compatible = await service.ListAsync(new WidgetGalleryFilterDto(null, null, "compatible", null, 1, 30));
        var detail = await service.GetDetailAsync(repoId, "clock");

        var item = incompatible.Items.Should().ContainSingle().Which;
        item.SdkCompatibility!.Reason.Should().Be("sdk_too_old");
        item.UpdateAvailable.Should().BeFalse();
        compatible.Items.Should().BeEmpty();
        detail.UpdateAvailable.Should().BeFalse();
        detail.SdkCompatibility!.Compatible.Should().BeFalse();
    }

    [Fact]
    public async Task CheckForUpdatesAsync_offers_no_release_the_host_would_refuse_and_says_why()
    {
        await SeedFloorAsync("1.6.0", installedVersion: "1.0.0");
        var installation = await db.WidgetInstallations.SingleAsync();

        var check = await service.CheckForUpdatesAsync(installation.Id);

        check.HasUpdate.Should().BeFalse();
        check.LatestVersion.Should().Be("2.0.0");
        check.SdkCompatibility!.Reason.Should().Be("sdk_too_old");
    }

    [Fact]
    public async Task Installed_widgets_and_choices_carry_the_verdict_on_their_own_copy()
    {
        await SeedFloorAsync("2.0.0", installedVersion: "2.0.0");

        var installed = await service.GetInstalledAsync();
        var choices = await service.GetInstalledChoicesAsync();

        installed.Single().SdkCompatibility!.Reason.Should().Be("sdk_major_mismatch");
        choices.Single().SdkCompatibility!.Compatible.Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"id":"clock"}""", false)]
    [InlineData("""{"id":"clock","minSdkVersion":"1.0.0"}""", true)]
    public async Task GetInstalledAsync_reads_the_name_of_a_widget_only_when_there_is_a_floor_to_judge(string content, bool read)
    {
        var backend = new ReadRecordingBackend(new InMemoryObjectStorageBackend());
        var provider = TestObjectStorageHelpers.CreateProvider(backend);
        var installationId = Guid.NewGuid();
        var (repoId, _) = await SeedRepoAndEntriesAsync(new[] { ("clock", "Clock", "2.0.0") });
        db.WidgetInstallations.Add(
            new WidgetInstallation(installationId, repoId, "clock", "2.0.0", null, DateTimeOffset.UtcNow, Guid.NewGuid()));
        await db.SaveChangesAsync();
        await provider.ForCore("widgets").PutBytesAsync(
            WidgetInstallation.InstallationContentKey(installationId), Encoding.UTF8.GetBytes(content));
        var reading = new WidgetGalleryService(db, Options.Create(defaultOptions), provider, new FakeAppVersion("1.0.0"), indexes: new IndexesConfigFromRows(db), host: Sdk150());

        await reading.GetInstalledAsync();

        backend.Reads.Any(key => key.EndsWith(WidgetInstallation.InstallationManifestKey(installationId), StringComparison.Ordinal))
            .Should().Be(read);
    }

    private sealed class ReadRecordingBackend(IObjectStorageBackend inner) : IObjectStorageBackend
    {
        public ConcurrentQueue<string> Reads { get; } = new();

        public string Name => inner.Name;

        public long MaxObjectSizeBytes => inner.MaxObjectSizeBytes;

        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) => inner.GetMetadataAsync(ns, key, ct);

        public Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct)
        {
            Reads.Enqueue(key);
            return inner.OpenReadAsync(ns, key, ct);
        }

        public Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct) =>
            inner.WriteAsync(ns, key, data, size, sensitive, ct);

        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) => inner.DeleteAsync(ns, key, ct);

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
            string? ns = null, CancellationToken ct = default) => inner.EnumerateAsync(ns, ct);
    }

    private sealed class FakeAppVersion : Reeve.Application.Versioning.IAppVersionProvider
    {
        public FakeAppVersion(string version)
        {
            InformationalVersion = version;
            var v = Reeve.PluginPackaging.SemVer.TryParse(version, out var parsedV) ? parsedV : default;
            Version = v;
        }

        public string InformationalVersion { get; }
        public Reeve.PluginPackaging.SemVer Version { get; }
    }

    public void Dispose()
    {
        db.Dispose();
    }

    [Fact]
    public async Task ListAsync_returns_empty_page_when_no_cache_entries()
    {
        var filter = new WidgetGalleryFilterDto(null, null, null, null, 1, 30);

        var result = await service.ListAsync(filter);

        result.Items.Should().BeEmpty();
        result.TotalCount.Should().Be(0);
        result.Page.Should().Be(1);
    }

    [Fact]
    public async Task ListAsync_respects_page_and_pageSize(
        )
    {
        var (repoId, _) = await SeedRepoAndEntriesAsync(
            Enumerable.Range(1, 10).Select(i => ($"w-{i}", $"Widget {i}", "1.0.0")).ToArray());

        var filter = new WidgetGalleryFilterDto(null, null, null, null, 2, 3);
        var result = await service.ListAsync(filter);

        result.TotalCount.Should().Be(10);
        result.Items.Should().HaveCount(3);
        result.Page.Should().Be(2);
        result.PageSize.Should().Be(3);
    }

    [Fact]
    public async Task ListAsync_uses_options_default_page_size_when_pageSize_is_zero()
    {
        await SeedRepoAndEntriesAsync(
            Enumerable.Range(1, 5).Select(i => ($"w-{i}", $"Widget {i}", "1.0.0")).ToArray());

        var filter = new WidgetGalleryFilterDto(null, null, null, null, 1, 0);
        var result = await service.ListAsync(filter);

        result.Items.Should().HaveCount(5);
        result.PageSize.Should().Be(30);
    }

    [Fact]
    public async Task ListAsync_filters_by_repository_id()
    {
        var (repoA, _) = await SeedRepoAndEntriesAsync(new[] { ("a1", "Widget A1", "1.0.0") });
        var (repoB, _) = await SeedRepoAndEntriesAsync(new[] { ("b1", "Widget B1", "1.0.0") });

        var filter = new WidgetGalleryFilterDto(null, repoA, null, null, 1, 30);
        var result = await service.ListAsync(filter);

        result.Items.Should().ContainSingle(i => i.WidgetId == "a1");
        result.Items.Should().NotContain(i => i.WidgetId == "b1");
    }

    [Fact]
    public async Task ListAsync_filters_by_category()
    {
        await SeedRepoAndEntriesAsync(new (string, string, string, string?)[]
        {
            ("energy-widget", "Energy Widget", "1.0.0", "energy"),
            ("device-ctrl", "Device Control", "1.0.0", "device-controls"),
        });

        var filter = new WidgetGalleryFilterDto("energy", null, null, null, 1, 30);
        var result = await service.ListAsync(filter);

        result.Items.Should().ContainSingle(i => i.WidgetId == "energy-widget");
        result.Items.Should().NotContain(i => i.WidgetId == "device-ctrl");
    }

    [Fact]
    public async Task ListAsync_filters_by_compatibility_status()
    {
        await SeedRepoAndEntriesAsync(new (string id, string name, string version, string? category, string? minBackendVersion)[]
        {
            ("needs-update-widget", "Needs Update Widget", "1.0.0", null, "3.0.0"),
            ("compat-widget", "Compatible Widget", "1.0.0", null, null),
        });

        var filter = new WidgetGalleryFilterDto(null, null, "needs-update", null, 1, 30);
        var result = await service.ListAsync(filter);

        result.Items.Should().ContainSingle(i => i.WidgetId == "needs-update-widget");
        result.Items.Should().NotContain(i => i.WidgetId == "compat-widget");
    }

    [Fact]
    public async Task ListAsync_search_matches_widget_name_case_insensitively()
    {
        await SeedRepoAndEntriesAsync(new[]
        {
            ("sankey", "Energy Flow Sankey", "1.0.0"),
            ("heatmap", "Presence Heatmap", "1.0.0"),
        });

        var filter = new WidgetGalleryFilterDto(null, null, null, "SANKEY", 1, 30);
        var result = await service.ListAsync(filter);

        result.Items.Should().ContainSingle(i => i.WidgetId == "sankey");
    }

    [Fact]
    public async Task ListAsync_search_matches_description_case_insensitively()
    {
        await SeedRepoAndEntriesAsync(new (string, string, string, string?, string?, string?)[]
        {
            ("sankey", "Energy Flow", "1.0.0", null, null, "A Sankey diagram widget"),
            ("heatmap", "Presence Map", "1.0.0", null, null, "Shows presence patterns"),
        });

        var filter = new WidgetGalleryFilterDto(null, null, null, "sankey diagram", 1, 30);
        var result = await service.ListAsync(filter);

        result.Items.Should().ContainSingle(i => i.WidgetId == "sankey");
    }

    [Fact]
    public async Task ListAsync_search_matches_tags_case_insensitively()
    {
        await SeedRepoAndEntriesAsync(new (string, string, string, string?, string?, string?, string[]?)[]
        {
            ("sankey", "Energy Flow", "1.0.0", null, null, null, new[] { "Energy", "Sankey", "Chart" }),
            ("heatmap", "Presence Map", "1.0.0", null, null, null, new[] { "Presence", "Heatmap" }),
        });

        var filter = new WidgetGalleryFilterDto(null, null, null, "chart", 1, 30);
        var result = await service.ListAsync(filter);

        result.Items.Should().ContainSingle(i => i.WidgetId == "sankey");
        result.Items.Should().NotContain(i => i.WidgetId == "heatmap");
    }

    [Fact]
    public async Task ListAsync_returns_empty_when_search_matches_nothing()
    {
        await SeedRepoAndEntriesAsync(new[] { ("w1", "Widget One", "1.0.0") });

        var filter = new WidgetGalleryFilterDto(null, null, null, "zzz-no-match", 1, 30);
        var result = await service.ListAsync(filter);

        result.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task ListAsync_shows_correct_install_count()
    {
        var userId1 = Guid.NewGuid();
        var userId2 = Guid.NewGuid();
        var (repoId, _) = await SeedRepoAndEntriesAsync(new[] { ("counted", "Counted Widget", "1.0.0") });

        db.WidgetInstallations.AddRange(
            new WidgetInstallation(Guid.NewGuid(), repoId, "counted", "1.0.0", null, DateTimeOffset.UtcNow, userId1),
            new WidgetInstallation(Guid.NewGuid(), repoId, "counted", "1.0.0", null, DateTimeOffset.UtcNow, userId1),
            new WidgetInstallation(Guid.NewGuid(), repoId, "counted", "1.0.0", null, DateTimeOffset.UtcNow, userId2));
        await db.SaveChangesAsync();

        var filter = new WidgetGalleryFilterDto(null, null, null, null, 1, 30);
        var result = await service.ListAsync(filter);

        result.Items.Should().ContainSingle(i => i.WidgetId == "counted")
            .Which.InstallCount.Should().Be(3);
    }

    [Fact]
    public async Task GetDetailAsync_returns_detail_with_MinBackendVersion_for_compatibility_matrix()
    {
        var (repoId, _) = await SeedRepoAndEntriesAsync(new (string, string, string, string?, string?, string?, string[]?)[]
        {
            ("energy-flow", "Energy Flow", "1.2.0", "energy", "2.5.0", "A flow widget", null),
        });

        var detail = await service.GetDetailAsync(repoId, "energy-flow");

        detail.MinBackendVersion.Should().Be("2.5.0",
            because: "the compatibility matrix (declared minBackendVersion) must be present in the detail response");
        detail.WidgetId.Should().Be("energy-flow");
        detail.Version.Should().Be("1.2.0");
        detail.ManifestJson.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task GetDetailAsync_throws_WidgetNotFoundException_for_unknown_widget()
    {
        Func<Task> act = () => service.GetDetailAsync(Guid.NewGuid(), "nonexistent");

        await act.Should().ThrowAsync<WidgetNotFoundException>();
    }

    [Fact]
    public async Task GetDetailAsync_returns_source_url_derived_from_repo_url()
    {
        var (repoId, _) = await SeedRepoAndEntriesAsync(new[]
        {
            ("link-widget", "Link Widget", "1.0.0"),
        });

        var detail = await service.GetDetailAsync(repoId, "link-widget");

        detail.SourceUrl.Should().NotBeNullOrWhiteSpace(
            because: "the detail response must carry a source repository deep-link");
        detail.SourceUrl.Should().Contain("link-widget");
    }

    [Fact]
    public async Task GetDetailAsync_returns_install_count()
    {
        var userId = Guid.NewGuid();
        var (repoId, _) = await SeedRepoAndEntriesAsync(new[] { ("install-count", "Install Count Widget", "1.0.0") });

        db.WidgetInstallations.Add(
            new WidgetInstallation(Guid.NewGuid(), repoId, "install-count", "1.0.0", null, DateTimeOffset.UtcNow, userId));
        await db.SaveChangesAsync();

        var detail = await service.GetDetailAsync(repoId, "install-count");

        detail.InstallCount.Should().Be(1);
    }

    [Fact]
    public async Task GetInstalledAsync_lists_every_household_installation_whoever_installed_it()
    {
        var (repoId, _) = await SeedRepoAndEntriesAsync(new[] { ("my-widget", "My Widget", "1.0.0"), ("their-widget", "Their Widget", "1.0.0") });

        db.WidgetInstallations.AddRange(
            new WidgetInstallation(Guid.NewGuid(), repoId, "my-widget", "1.0.0", null, DateTimeOffset.UtcNow, Guid.NewGuid()),
            new WidgetInstallation(Guid.NewGuid(), repoId, "their-widget", "1.0.0", null, DateTimeOffset.UtcNow, Guid.NewGuid()));
        await db.SaveChangesAsync();

        var result = await service.GetInstalledAsync();

        result.Select(i => i.WidgetId).Should().BeEquivalentTo("my-widget", "their-widget");
    }

    [Fact]
    public async Task GetInstalledAsync_returns_empty_when_nothing_is_installed()
    {
        var result = await service.GetInstalledAsync();

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetInstalledChoicesAsync_names_every_household_installation_after_its_own_manifest_copy()
    {
        var (repoId, _) = await SeedRepoAndEntriesAsync(new[] { ("light-group", "Room Light Group v2", "2.0.0") });
        var installationId = Guid.NewGuid();
        db.WidgetInstallations.Add(
            new WidgetInstallation(installationId, repoId, "light-group", "1.2.0", null, DateTimeOffset.UtcNow, Guid.NewGuid()));
        await db.SaveChangesAsync();
        await storageProvider.ForCore("widgets").PutBytesAsync(
            WidgetInstallation.InstallationManifestKey(installationId),
            Encoding.UTF8.GetBytes("""{"id":"light-group","name":"Room Light Group","version":"1.2.0","manifestFile":"widget.json","bundleFiles":["index.js"],"checksum":"sha256:aabbcc"}"""));

        var result = await service.GetInstalledChoicesAsync();

        result.Should().ContainSingle().Which.Should().Be(
            new InstalledWidgetChoiceDto(installationId, repoId, "light-group", "Room Light Group", "1.2.0"));
    }

    [Fact]
    public async Task CheckForUpdatesAsync_on_the_listed_version_offers_no_update()
    {
        var userId = Guid.NewGuid();
        var (repoId, _) = await SeedRepoAndEntriesAsync(new[] { ("up-to-date", "Up-to-date Widget", "3.0.0") });

        var installationId = Guid.NewGuid();
        db.WidgetInstallations.Add(
            new WidgetInstallation(installationId, repoId, "up-to-date", "3.0.0", null, DateTimeOffset.UtcNow, userId));
        await db.SaveChangesAsync();

        var result = await service.CheckForUpdatesAsync(installationId);

        result.HasUpdate.Should().BeFalse();
        result.InstalledVersion.Should().Be("3.0.0");
        result.LatestVersion.Should().Be("3.0.0");
    }

    [Fact]
    public async Task CheckForUpdatesAsync_returns_hasUpdate_true_when_newer_version_in_cache()
    {
        var userId = Guid.NewGuid();
        var (repoId, _) = await SeedRepoAndEntriesAsync(new[] { ("stale-widget", "Stale Widget", "2.0.0") });

        var installationId = Guid.NewGuid();
        db.WidgetInstallations.Add(
            new WidgetInstallation(installationId, repoId, "stale-widget", "1.0.0", null, DateTimeOffset.UtcNow, userId));
        await db.SaveChangesAsync();

        var result = await service.CheckForUpdatesAsync(installationId);

        result.HasUpdate.Should().BeTrue();
        result.InstalledVersion.Should().Be("1.0.0");
        result.LatestVersion.Should().Be("2.0.0");
    }

    [Fact]
    public async Task CheckForUpdatesAsync_offers_no_update_to_a_tampered_newer_version()
    {
        var userId = Guid.NewGuid();
        var (repoId, _) = await SeedRepoAndEntriesAsync(new[] { ("tampered-widget", "Tampered Widget", "2.0.0") });
        var entry = await db.WidgetCacheEntries.SingleAsync(e => e.WidgetId == "tampered-widget");
        entry.Update("2.0.0", entry.Checksum, isTampered: true, DateTimeOffset.UtcNow);

        var installationId = Guid.NewGuid();
        db.WidgetInstallations.Add(
            new WidgetInstallation(installationId, repoId, "tampered-widget", "1.0.0", null, DateTimeOffset.UtcNow, userId));
        await db.SaveChangesAsync();

        var result = await service.CheckForUpdatesAsync(installationId);

        result.HasUpdate.Should().BeFalse();
    }

    [Fact]
    public async Task CheckForUpdatesAsync_throws_WidgetInstallationNotFoundException_for_unknown_installation()
    {
        Func<Task> act = () => service.CheckForUpdatesAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<WidgetInstallationNotFoundException>();
    }

    [Fact]
    public async Task ListAsync_compatible_status_when_no_minBackendVersion_declared()
    {
        await SeedRepoAndEntriesAsync(new (string, string, string, string?, string?)[]
        {
            ("compat-widget", "Compatible Widget", "1.0.0", null, null),
        });

        var filter = new WidgetGalleryFilterDto(null, null, "compatible", null, 1, 30);
        var result = await service.ListAsync(filter);

        result.Items.Should().ContainSingle(i => i.WidgetId == "compat-widget");
    }

    [Fact]
    public async Task ListAsync_needs_update_status_when_minBackendVersion_is_declared()
    {
        await SeedRepoAndEntriesAsync(new (string, string, string, string?, string?)[]
        {
            ("needs-update", "Needs Update Widget", "1.0.0", null, "99.0.0"),
        });

        var filter = new WidgetGalleryFilterDto(null, null, "needs-update", null, 1, 30);
        var result = await service.ListAsync(filter);

        result.Items.Should().ContainSingle(i => i.WidgetId == "needs-update");
    }

    private Task<(Guid RepositoryId, Guid[] EntryIds)> SeedRepoAndEntriesAsync(
        (string id, string name, string version)[] widgets)
        => SeedRepoAndEntriesAsync(widgets.Select(w => (w.id, w.name, w.version, (string?)null, (string?)null)).ToArray());

    private Task<(Guid RepositoryId, Guid[] EntryIds)> SeedRepoAndEntriesAsync(
        (string id, string name, string version, string? category)[] widgets)
        => SeedRepoAndEntriesAsync(widgets.Select(w => (w.id, w.name, w.version, w.category, (string?)null)).ToArray());

    private Task<(Guid RepositoryId, Guid[] EntryIds)> SeedRepoAndEntriesAsync(
        (string id, string name, string version, string? category, string? minBackendVersion)[] widgets)
        => SeedRepoAndEntriesAsync(widgets.Select(w => (w.id, w.name, w.version, w.category, w.minBackendVersion, (string?)null, (string[]?)null)).ToArray());

    private Task<(Guid RepositoryId, Guid[] EntryIds)> SeedRepoAndEntriesAsync(
        (string id, string name, string version, string? category, string? minBackendVersion, string? description)[] widgets)
        => SeedRepoAndEntriesAsync(widgets.Select(w => (w.id, w.name, w.version, w.category, w.minBackendVersion, w.description, (string[]?)null)).ToArray());

    private async Task<(Guid RepositoryId, Guid[] EntryIds)> SeedRepoAndEntriesAsync(
        (string id, string name, string version, string? category, string? minBackendVersion, string? description, string[]? tags)[] widgets)
    {
        var repo = new WidgetRepository(
            Guid.NewGuid(),
            $"Test Repo {Guid.NewGuid():N}",
            "https://github.com/test/widgets",
            "main",
            string.Empty,
            null,
            enabled: true,
            WidgetTrustLevel.Community,
            Guid.NewGuid(),
            DateTimeOffset.UtcNow);

        db.WidgetRepositories.Add(repo);

        var entryIds = new List<Guid>();
        var widgetStore = storageProvider.ForCore("widgets");

        foreach (var (id, name, version, category, minBackendVersion, description, tags) in widgets)
        {
            var manifestEntry = new WidgetManifestEntry(
                Id: id,
                Name: name,
                Version: version,
                ManifestFile: $"widgets/{id}/widget.json",
                BundleFiles: new[] { $"widgets/{id}/widget.js" },
                Checksum: "sha256:aabbcc",
                Tags: tags,
                Description: description);

            var contentObj = new
            {
                id,
                displayName = name,
                category,
                minBackendVersion,
                description,
            };

            var entryId = Guid.NewGuid();
            var entry = new WidgetCacheEntry(
                entryId,
                repo.Id,
                id,
                version,
                "sha256:aabbcc",
                false,
                DateTimeOffset.UtcNow);
            db.WidgetCacheEntries.Add(entry);

            var manifestJson = JsonSerializer.Serialize(manifestEntry);
            var contentJson = JsonSerializer.Serialize(contentObj);
            await widgetStore.PutBytesAsync(entry.ManifestKey, Encoding.UTF8.GetBytes(manifestJson));
            await widgetStore.PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes(contentJson));

            entryIds.Add(entryId);
        }

        await db.SaveChangesAsync();
        return (repo.Id, entryIds.ToArray());
    }
}
