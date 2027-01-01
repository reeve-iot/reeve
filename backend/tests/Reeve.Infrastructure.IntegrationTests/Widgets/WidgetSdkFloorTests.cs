using System.Formats.Tar;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Repositories;
using Reeve.Application.Versioning;
using Reeve.Application.Widgets;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Widgets;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginPackaging;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.IntegrationTests.Widgets;

[Collection("InfrastructureIntegration")]
public sealed class WidgetSdkFloorTests
{
    private const string WidgetId = "clock";

    private static readonly Guid OwnerUserId = Guid.NewGuid();

    private static readonly DateTimeOffset Now = new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("1.6.0", "sdk_too_old", "Upgrade Reeve", "newer")]
    [InlineData("2.0.0", "sdk_major_mismatch", "Upgrade Reeve", "major_newer")]
    [InlineData("0.9.0", "sdk_major_mismatch", "publisher", "major_older")]
    public async Task An_install_whose_floor_the_host_does_not_meet_is_refused_and_stores_nothing(
        string floor, string reason, string remedy, string database)
    {
        var databaseName = $"widget_sdk_install_refused_{database}";
        using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var repoId = await SeedCatalogAsync(db, WidgetJson("1.0.0", floor));
        var writes = new List<string>();

        var refusal = await Record.ExceptionAsync(() => BuildService(db, ProviderOver(db, writes.Add))
            .InstallWidgetAsync(OwnerUserId, repoId, WidgetId, CancellationToken.None));

        var refused = refusal.Should().BeOfType<WidgetSdkIncompatibleException>().Which;
        refused.Reason.Should().Be(reason);
        refused.Message.Should().Contain(floor).And.Contain("1.5.0").And.Contain(remedy);
        writes.Should().BeEmpty();
        using var reader = await TestDbContextFactory.CreateAsync(databaseName, ensureFresh: false);
        (await reader.WidgetInstallations.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_update_whose_floor_the_host_does_not_meet_is_refused_and_copies_nothing()
    {
        const string DatabaseName = "widget_sdk_update_refused";
        using var db = await TestDbContextFactory.CreateAsync(DatabaseName);
        var repoId = await SeedCatalogAsync(db, WidgetJson("1.0.0", floor: null));
        var installed = await BuildService(db, ProviderOver(db))
            .InstallWidgetAsync(OwnerUserId, repoId, WidgetId, CancellationToken.None);
        await PublishReleaseAsync(db, repoId, "2.0.0", WidgetJson("2.0.0", "1.6.0"));
        var writes = new List<string>();
        var service = BuildService(db, ProviderOver(db, writes.Add));

        var refusal = await Record.ExceptionAsync(
            () => service.UpdateWidgetAsync(OwnerUserId, installed.Id, CancellationToken.None));

        refusal.Should().BeOfType<WidgetSdkIncompatibleException>().Which.Reason.Should().Be("sdk_too_old");
        writes.Should().BeEmpty();
        db.ChangeTracker.Clear();
        (await service.GetInstalledManifestJsonAsync(installed.Id, CancellationToken.None))
            .Should().Be(WidgetJson("1.0.0", floor: null));
        (await db.WidgetInstallations.AsNoTracking().SingleAsync()).InstalledVersion.Should().Be("1.0.0");
    }

    [Fact]
    public async Task An_update_the_host_would_refuse_is_not_offered()
    {
        const string DatabaseName = "widget_sdk_update_not_offered";
        using var db = await TestDbContextFactory.CreateAsync(DatabaseName);
        var repoId = await SeedCatalogAsync(db, WidgetJson("1.0.0", floor: null));
        var service = BuildService(db, ProviderOver(db));
        await service.InstallWidgetAsync(OwnerUserId, repoId, WidgetId, CancellationToken.None);
        await PublishReleaseAsync(db, repoId, "2.0.0", WidgetJson("2.0.0", "1.6.0"));

        var updates = await service.CheckForUpdatesAsync(CancellationToken.None);
        var listed = (await service.ListWidgetsAsync(null, null, null, null, CancellationToken.None)).Single();
        var details = await service.GetWidgetDetailsAsync(repoId, WidgetId, CancellationToken.None);

        updates.Should().BeEmpty();
        listed.UpdateAvailable.Should().BeFalse();
        listed.SdkCompatibility!.Reason.Should().Be("sdk_too_old");
        details.UpdateAvailable.Should().BeFalse();
        details.SdkCompatibility!.Compatible.Should().BeFalse();
        details.SdkCompatibility.RequiredSdkVersion.Should().Be("1.6.0");
        details.SdkCompatibility.ProvidedSdkVersion.Should().Be("1.5.0");
    }

    [Fact]
    public async Task A_widget_without_a_floor_installs_and_updates_whatever_backend_version_it_names()
    {
        const string DatabaseName = "widget_sdk_absent_floor";
        using var db = await TestDbContextFactory.CreateAsync(DatabaseName);
        var repoId = await SeedCatalogAsync(db, """{"id":"clock","version":"1.0.0","minBackendVersion":"99.0.0"}""");
        var service = BuildService(db, ProviderOver(db));
        var installed = await service.InstallWidgetAsync(OwnerUserId, repoId, WidgetId, CancellationToken.None);
        await PublishReleaseAsync(db, repoId, "2.0.0", """{"id":"clock","version":"2.0.0","minBackendVersion":"99.0.0"}""");

        var offered = await service.CheckForUpdatesAsync(CancellationToken.None);
        var details = await service.GetWidgetDetailsAsync(repoId, WidgetId, CancellationToken.None);
        var updated = await service.UpdateWidgetAsync(OwnerUserId, installed.Id, CancellationToken.None);
        var compatibility = await service.GetInstalledCompatibilityAsync(installed.Id, CancellationToken.None);

        offered.Should().ContainSingle();
        details.SdkCompatibility.Should().BeNull();
        updated.InstalledVersion.Should().Be("2.0.0");
        compatibility.SdkCompatibility.Should().BeNull();
    }

    [Fact]
    public async Task An_installed_widget_whose_floor_is_no_longer_met_stays_and_says_why()
    {
        const string DatabaseName = "widget_sdk_installed_downgrade";
        using var db = await TestDbContextFactory.CreateAsync(DatabaseName);
        var repoId = await SeedCatalogAsync(db, WidgetJson("1.0.0", "1.5.0"));
        var installed = await BuildService(db, ProviderOver(db))
            .InstallWidgetAsync(OwnerUserId, repoId, WidgetId, CancellationToken.None);
        var downgraded = BuildService(db, ProviderOver(db), sdk: "1.4.0");

        var compatibility = await downgraded.GetInstalledCompatibilityAsync(installed.Id, CancellationToken.None);

        compatibility.SdkCompatibility!.Compatible.Should().BeFalse();
        compatibility.SdkCompatibility.Reason.Should().Be("sdk_too_old");
        compatibility.SdkCompatibility.Message.Should().Contain("Clock").And.Contain("1.5.0").And.Contain("1.4.0");
        (await downgraded.GetInstalledRuntimeAsync(installed.Id, CancellationToken.None)).BundleFiles.Should().Equal("bundle.js");
    }

    [Theory]
    [InlineData("minBackendVersion")]
    [InlineData("maxBackendVersion")]
    public async Task A_cached_release_that_names_both_is_refused_at_install_and_stores_nothing(string other)
    {
        var databaseName = $"widget_sdk_cached_both_{other.ToLowerInvariant()}";
        using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var repoId = await SeedCatalogAsync(db, $$"""{"id":"clock","minSdkVersion":"1.0.0","{{other}}":"1.0.0"}""");
        var writes = new List<string>();

        var refusal = await Record.ExceptionAsync(() => BuildService(db, ProviderOver(db, writes.Add))
            .InstallWidgetAsync(OwnerUserId, repoId, WidgetId, CancellationToken.None));

        refusal.Should().BeOfType<InvalidWidgetManifestException>().Which.Message
            .Should().Contain("minSdkVersion").And.Contain(other);
        writes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"minSdkVersion\":\"1.0.0\",\"minBackendVersion\":\"1.0.0\"", "both")]
    [InlineData("\"minSdkVersion\":\"soon\"", "not_a_version")]
    public async Task A_sync_refuses_an_invalid_manifest(string fields, string database)
    {
        var databaseName = $"widget_sdk_sync_invalid_{database}";
        using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var repoId = await SeedCatalogAsync(db, WidgetJson("1.0.0", floor: null));
        var service = BuildService(db, ProviderOver(db), ociClient: SourceServing($$"""{"id":"clock",{{fields}}}"""));
        var repo = await db.WidgetRepositories.SingleAsync(r => r.Id == repoId);

        var refusal = await Record.ExceptionAsync(() => service.SyncRepositoryInternalAsync(repo, CancellationToken.None));

        refusal.Should().BeOfType<InvalidWidgetManifestException>().Which.Message.Should().Contain("minSdkVersion");
        repo.LastSyncStatus.Should().Be(WidgetSyncStatus.Error);
    }

    private static IOciArtifactClient SourceServing(string widgetJson)
    {
        const string ConfigBlob = """{"id":"clock","name":"Clock","version":"2.0.0","manifestFile":"widget.json","bundleFiles":["index.js"],"checksum":"sha256:x"}""";
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Ustar, leaveOpen: true))
        {
            foreach (var (name, content) in new[] { ("widget.json", widgetJson), ("index.js", "next();") })
            {
                writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)),
                });
            }
        }

        var client = Substitute.For<IOciArtifactClient>();
        client.ListTagsAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { "2.0.0" });
        client.GetPluginDescriptorAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new OciPluginDescriptor(Encoding.UTF8.GetBytes(ConfigBlob), "application/json",
                "sha256:1111", "application/vnd.reeve.widget.layer.v1.tar", "sha256:2222"));
        client.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(tar.ToArray());
        return client;
    }

    private static string WidgetJson(string version, string? floor) =>
        floor is null
            ? $$"""{"id":"clock","version":"{{version}}"}"""
            : $$"""{"id":"clock","version":"{{version}}","minSdkVersion":"{{floor}}"}""";

    private static async Task PublishReleaseAsync(ReeveDbContext db, Guid repoId, string version, string widgetJson)
    {
        var entry = await db.WidgetCacheEntries.SingleAsync(e => e.RepositoryId == repoId);
        entry.Update(version, "sha256:feedface", isTampered: false, Now);
        await db.SaveChangesAsync();
        var storage = ProviderOver(db).ForCore("widgets");
        await storage.PutBytesAsync(entry.ManifestKey, Encoding.UTF8.GetBytes(BundleManifest(version)));
        await storage.PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes(widgetJson));
        db.ChangeTracker.Clear();
    }

    private static string BundleManifest(string version) =>
        $$"""{"id":"clock","name":"Clock","version":"{{version}}","manifestFile":"widget.json","bundleFiles":["bundle.js"],"checksum":"sha256:deadbeef"}""";

    private static async Task<Guid> SeedCatalogAsync(ReeveDbContext db, string widgetJson)
    {
        await db.SeedUserAsync(OwnerUserId);

        var repo = new WidgetRepository(
            Guid.NewGuid(), "Test Widgets", "https://github.com/owner/widgets", "main", "/",
            null, true, WidgetTrustLevel.Community, OwnerUserId, Now);
        db.WidgetRepositories.Add(repo);
        var entry = new WidgetCacheEntry(
            Guid.NewGuid(), repo.Id, WidgetId, "1.0.0", "sha256:deadbeef", isTampered: false, Now);
        db.WidgetCacheEntries.Add(entry);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var storage = ProviderOver(db).ForCore("widgets");
        await storage.PutBytesAsync(entry.CacheFileKeyPrefix + "bundle.js", Encoding.UTF8.GetBytes("widget();"));
        await storage.PutBytesAsync(entry.ManifestKey, Encoding.UTF8.GetBytes(BundleManifest("1.0.0")));
        await storage.PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes(widgetJson));
        db.ChangeTracker.Clear();

        return repo.Id;
    }

    private static IObjectStorageProvider ProviderOver(ReeveDbContext db, Action<string>? onWrite = null)
    {
        IObjectStorageBackend backend = new DatabaseObjectStorageBackend(
            db, new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider), BackendCapReader.CreateForTests());

        if (onWrite is not null)
            backend = new ObservedWrites(backend, onWrite);

        return TestObjectStorageProviderHelpers.CreateProvider(backend);
    }

    private static WidgetRepositoryService BuildService(
        ReeveDbContext db, IObjectStorageProvider provider, string sdk = "1.5.0", IOciArtifactClient? ociClient = null)
    {
        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        SemVer.TryParse(sdk, out var provided).Should().BeTrue();

        return new WidgetRepositoryService(
            db, audit, new TestClock(Now), httpClientFactory: null!, provider,
            hostPolicy: null!, credentialStore: null!, ociClient: ociClient!, ssrfGuard: null!,
            blockedEgressRecorder: null!, indexesConfig: Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
            repositorySyncs: Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(),
            host: new HostRuntimeVersion(Environment.Version.Major) { SdkVersion = provided });
    }

    private sealed class ObservedWrites(IObjectStorageBackend inner, Action<string> onWrite) : IObjectStorageBackend
    {
        public string Name => inner.Name;

        public long MaxObjectSizeBytes => inner.MaxObjectSizeBytes;

        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) =>
            inner.GetMetadataAsync(ns, key, ct);

        public Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct) =>
            inner.OpenReadAsync(ns, key, ct);

        public Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
        {
            onWrite(key);
            return inner.WriteAsync(ns, key, data, size, sensitive, ct);
        }

        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) =>
            inner.DeleteAsync(ns, key, ct);

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
            string? ns = null, CancellationToken ct = default) =>
            inner.EnumerateAsync(ns, ct);
    }
}
