using System.Formats.Tar;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Repositories;
using Reeve.Application.Widgets;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Widgets;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.IntegrationTests.Widgets;

[Collection("InfrastructureIntegration")]
public sealed class WidgetInstallUnitOfWorkTests
{
    private const string WidgetId = "clock";

    private static readonly Guid OwnerUserId = Guid.NewGuid();

    private static readonly DateTimeOffset Now = new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_failed_file_copy_leaves_neither_an_installation_row_nor_its_copies()
    {
        const string DatabaseName = "widget_install_failed_copy_leaves_nothing";
        using var db = await TestDbContextFactory.CreateAsync(DatabaseName);

        var repoId = await SeedCatalogAsync(db);

        var copies = 0;
        var provider = ProviderOver(db, (ns, key) =>
        {
            if (key.Contains("/files/", StringComparison.Ordinal) && ++copies == 2)
                throw new IOException("simulated object-storage failure mid file copy");
        });

        var service = BuildService(db, provider);

        var install = await Record.ExceptionAsync(
            () => service.InstallWidgetAsync(OwnerUserId, repoId, WidgetId, CancellationToken.None));

        install.Should().BeOfType<IOException>("the copy failure is what must surface to the caller");
        copies.Should().Be(2, "the fault must have fired on the second copy, after the first one landed");

        using var reader = await TestDbContextFactory.CreateAsync(DatabaseName, ensureFresh: false);
        (await reader.WidgetInstallations.CountAsync())
            .Should().Be(0,
                "the installation row must not outlive a copy that failed — every file read on it would " +
                "answer 404 while the widget still reads as installed");

        (await InstallationFileKeysAsync(reader))
            .Should().BeEmpty(
                "the copies made before the failure belong to an installation that does not exist, so " +
                "nothing will ever reference or reap them");
    }

    [Fact]
    public async Task An_install_whose_repository_is_removed_meanwhile_answers_not_found_and_leaves_no_files()
    {
        const string DatabaseName = "widget_install_racing_repository_removal";
        using var db = await TestDbContextFactory.CreateAsync(DatabaseName);

        var repoId = await SeedCatalogAsync(db);
        var removed = false;
        var racing = ProviderOver(db, (_, key) =>
        {
            if (removed || !key.Contains("/files/", StringComparison.Ordinal))
                return;
            removed = true;
            using var other = TestDbContextFactory.CreateAsync(DatabaseName, ensureFresh: false).GetAwaiter().GetResult();
            other.WidgetRepositories.Where(r => r.Id == repoId).ExecuteDelete();
        });

        var install = await Record.ExceptionAsync(
            () => BuildService(db, racing).InstallWidgetAsync(OwnerUserId, repoId, WidgetId, CancellationToken.None));

        removed.Should().BeTrue("the repository must have gone while the install was copying its files");
        install.Should().BeOfType<WidgetNotFoundException>();
        using var reader = await TestDbContextFactory.CreateAsync(DatabaseName, ensureFresh: false);
        (await InstallationFileKeysAsync(reader)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_successful_install_records_the_row_and_its_copies()
    {
        const string DatabaseName = "widget_install_success_records_row_and_copies";
        using var db = await TestDbContextFactory.CreateAsync(DatabaseName);

        var repoId = await SeedCatalogAsync(db);
        var provider = ProviderOver(db, onWrite: null);
        var service = BuildService(db, provider);

        var dto = await service.InstallWidgetAsync(OwnerUserId, repoId, WidgetId, CancellationToken.None);

        using var reader = await TestDbContextFactory.CreateAsync(DatabaseName, ensureFresh: false);
        (await reader.WidgetInstallations.CountAsync(i => i.Id == dto.Id))
            .Should().Be(1, "a successful install must record its row");

        (await InstallationFileKeysAsync(reader))
            .Should().BeEquivalentTo(
                new[] { $"{dto.Id}/files/bundle.js", $"{dto.Id}/files/styles.css" },
                "the files the release lists are copied, and a file only an earlier release listed is not");
    }

    [Fact]
    public async Task An_installed_widget_keeps_its_own_bundle_list_and_manifest_after_the_repository_moves_on()
    {
        const string DatabaseName = "widget_install_keeps_its_manifest_after_sync";
        using var db = await TestDbContextFactory.CreateAsync(DatabaseName);

        var repoId = await SeedCatalogAsync(db);
        var provider = ProviderOver(db, onWrite: null);
        var service = BuildService(db, provider);
        var installed = await service.InstallWidgetAsync(OwnerUserId, repoId, WidgetId, CancellationToken.None);

        var entry = await db.WidgetCacheEntries.AsNoTracking().SingleAsync(e => e.RepositoryId == repoId);
        var storage = provider.ForCore("widgets");
        await storage.PutBytesAsync(entry.ManifestKey, Encoding.UTF8.GetBytes(BundleManifest("2.0.0", "bundle.3f9c.js")));
        await storage.PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes(WidgetJson("2.0.0")));
        db.ChangeTracker.Clear();

        var runtime = await service.GetInstalledRuntimeAsync(installed.Id, CancellationToken.None);
        var manifest = await service.GetInstalledManifestJsonAsync(installed.Id, CancellationToken.None);
        var bundle = await service.GetInstalledFileAsync(installed.Id, "bundle.js", CancellationToken.None);

        runtime.BundleFiles.Should().Equal("bundle.js", "styles.css");
        manifest.Should().Be(WidgetJson("1.0.0"));
        Encoding.UTF8.GetString(bundle.Content).Should().Be("widget();");
    }

    [Fact]
    public async Task An_update_rewrites_the_installation_under_the_same_id_with_the_listed_release()
    {
        const string DatabaseName = "widget_update_rewrites_in_place";
        using var db = await TestDbContextFactory.CreateAsync(DatabaseName);

        var repoId = await SeedCatalogAsync(db);
        var provider = ProviderOver(db, onWrite: null);
        var service = BuildService(db, provider);
        var installed = await service.InstallWidgetAsync(OwnerUserId, repoId, WidgetId, CancellationToken.None);
        await PublishReleaseAsync(db, provider, repoId, "2.0.0", "bundle.3f9c.js", "widget(2);");

        var updated = await service.UpdateWidgetAsync(OwnerUserId, installed.Id, CancellationToken.None);
        db.ChangeTracker.Clear();

        updated.Id.Should().Be(installed.Id, "dashboards name the installation id, so an update must keep it");
        updated.InstalledVersion.Should().Be("2.0.0");
        var runtime = await service.GetInstalledRuntimeAsync(installed.Id, CancellationToken.None);
        runtime.BundleFiles.Should().Equal("bundle.3f9c.js");
        (await service.GetInstalledManifestJsonAsync(installed.Id, CancellationToken.None)).Should().Be(WidgetJson("2.0.0"));
        Encoding.UTF8.GetString((await service.GetInstalledFileAsync(installed.Id, "bundle.3f9c.js", CancellationToken.None)).Content)
            .Should().Be("widget(2);");
        using var reader = await TestDbContextFactory.CreateAsync(DatabaseName, ensureFresh: false);
        (await InstallationFileKeysAsync(reader)).Should().Equal(
            new[] { $"{installed.Id}/files/bundle.3f9c.js" },
            "files the new release no longer lists are removed from the installation");
        (await reader.WidgetInstallations.SingleAsync()).InstalledVersion.Should().Be("2.0.0");
    }

    [Fact]
    public async Task An_update_to_the_release_already_installed_is_refused()
    {
        const string DatabaseName = "widget_update_refuses_same_release";
        using var db = await TestDbContextFactory.CreateAsync(DatabaseName);

        var repoId = await SeedCatalogAsync(db);
        var provider = ProviderOver(db, onWrite: null);
        var service = BuildService(db, provider);
        var installed = await service.InstallWidgetAsync(OwnerUserId, repoId, WidgetId, CancellationToken.None);
        db.ChangeTracker.Clear();

        var refusal = await Record.ExceptionAsync(() => service.UpdateWidgetAsync(OwnerUserId, installed.Id, CancellationToken.None));

        refusal.Should().BeOfType<WidgetUpdateRefusedException>()
            .Which.Code.Should().Be(WidgetUpdateRefusedException.UpToDateCode);
    }

    [Fact]
    public async Task An_update_of_a_widget_the_repository_no_longer_lists_is_refused_and_keeps_the_installed_release()
    {
        const string DatabaseName = "widget_update_refuses_unlisted_widget";
        using var db = await TestDbContextFactory.CreateAsync(DatabaseName);

        var repoId = await SeedCatalogAsync(db);
        var provider = ProviderOver(db, onWrite: null);
        var service = BuildService(db, provider);
        var installed = await service.InstallWidgetAsync(OwnerUserId, repoId, WidgetId, CancellationToken.None);
        await db.WidgetCacheEntries.Where(e => e.RepositoryId == repoId).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();

        var refusal = await Record.ExceptionAsync(() => service.UpdateWidgetAsync(OwnerUserId, installed.Id, CancellationToken.None));

        refusal.Should().BeOfType<WidgetUpdateRefusedException>()
            .Which.Code.Should().Be(WidgetUpdateRefusedException.NotListedCode);
        (await service.GetInstalledManifestJsonAsync(installed.Id, CancellationToken.None)).Should().Be(WidgetJson("1.0.0"));
    }

    [Fact]
    public async Task An_update_that_loses_its_installation_to_an_uninstall_answers_not_found_and_leaves_no_files()
    {
        const string DatabaseName = "widget_update_racing_uninstall";
        using var db = await TestDbContextFactory.CreateAsync(DatabaseName);

        var repoId = await SeedCatalogAsync(db);
        var installed = await BuildService(db, ProviderOver(db, onWrite: null))
            .InstallWidgetAsync(OwnerUserId, repoId, WidgetId, CancellationToken.None);
        await PublishReleaseAsync(db, ProviderOver(db, onWrite: null), repoId, "2.0.0", "bundle.3f9c.js", "widget(2);");

        var uninstalled = false;
        var racing = ProviderOver(db, (_, key) =>
        {
            if (uninstalled || !key.StartsWith($"{installed.Id}/", StringComparison.Ordinal))
                return;
            uninstalled = true;
            using var other = TestDbContextFactory.CreateAsync(DatabaseName, ensureFresh: false).GetAwaiter().GetResult();
            other.WidgetInstallations.Where(i => i.Id == installed.Id).ExecuteDelete();
        });

        var update = await Record.ExceptionAsync(
            () => BuildService(db, racing).UpdateWidgetAsync(OwnerUserId, installed.Id, CancellationToken.None));

        uninstalled.Should().BeTrue("the installation must have gone while the update was writing its files");
        update.Should().BeOfType<WidgetInstallationNotFoundException>();
        using var reader = await TestDbContextFactory.CreateAsync(DatabaseName, ensureFresh: false);
        (await reader.ObjectStorageObjects.AsNoTracking()
                .CountAsync(o => o.Namespace == "core:widgets" && o.Key.StartsWith(installed.Id.ToString())))
            .Should().Be(0, "nothing may stay under an installation that no longer exists");
    }

    [Fact]
    public async Task A_sync_that_finds_another_widget_in_the_source_drops_the_old_one_so_its_installation_is_told_it_is_no_longer_listed()
    {
        const string DatabaseName = "widget_sync_drops_unlisted_widget";
        using var db = await TestDbContextFactory.CreateAsync(DatabaseName);

        var repoId = await SeedCatalogAsync(db);
        var installed = await BuildService(db, ProviderOver(db, onWrite: null))
            .InstallWidgetAsync(OwnerUserId, repoId, WidgetId, CancellationToken.None);
        db.ChangeTracker.Clear();
        var service = BuildService(db, ProviderOver(db, onWrite: null), SourceServing("clock-next", "2.0.0"));

        var repo = await db.WidgetRepositories.SingleAsync(r => r.Id == repoId);
        await service.SyncRepositoryInternalAsync(repo, CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await db.WidgetCacheEntries.AsNoTracking().Where(e => e.RepositoryId == repoId).Select(e => e.WidgetId).ToListAsync())
            .Should().Equal("clock-next");
        (await db.ObjectStorageObjects.AsNoTracking()
                .CountAsync(o => o.Namespace == "core:widgets" && o.Key.StartsWith($"{repoId}/{WidgetId}/")))
            .Should().Be(0, "the cache of a widget the source no longer serves goes with its entry");
        var refusal = await Record.ExceptionAsync(() => service.UpdateWidgetAsync(OwnerUserId, installed.Id, CancellationToken.None));
        refusal.Should().BeOfType<WidgetUpdateRefusedException>()
            .Which.Code.Should().Be(WidgetUpdateRefusedException.NotListedCode);
        (await service.GetInstalledManifestJsonAsync(installed.Id, CancellationToken.None)).Should().Be(WidgetJson("1.0.0"));
    }

    private static IOciArtifactClient SourceServing(string widgetId, string version)
    {
        var configBlob = $$"""{"id":"{{widgetId}}","name":"Clock next","version":"{{version}}","manifestFile":"widget.json","bundleFiles":["index.js"],"checksum":"sha256:x"}""";
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Ustar, leaveOpen: true))
        {
            foreach (var (name, content) in new[] { ("widget.json", $$"""{"id":"{{widgetId}}","version":"{{version}}"}"""), ("index.js", "next();") })
            {
                writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)),
                });
            }
        }
        var layer = tar.ToArray();

        var client = Substitute.For<IOciArtifactClient>();
        client.ListTagsAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { version });
        client.GetPluginDescriptorAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new OciPluginDescriptor(Encoding.UTF8.GetBytes(configBlob), "application/json",
                "sha256:1111", "application/vnd.reeve.widget.layer.v1.tar", "sha256:2222"));
        client.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(layer);
        return client;
    }

    private static async Task PublishReleaseAsync(
        ReeveDbContext db, IObjectStorageProvider provider, Guid repoId, string version, string bundleFile, string bundle)
    {
        var entry = await db.WidgetCacheEntries.SingleAsync(e => e.RepositoryId == repoId);
        entry.Update(version, "sha256:feedface", isTampered: false, Now);
        await db.SaveChangesAsync();
        var storage = provider.ForCore("widgets");
        await storage.PutBytesAsync(entry.CacheFileKeyPrefix + bundleFile, Encoding.UTF8.GetBytes(bundle));
        await storage.PutBytesAsync(entry.ManifestKey, Encoding.UTF8.GetBytes(BundleManifest(version, bundleFile)));
        await storage.PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes(WidgetJson(version)));
        db.ChangeTracker.Clear();
    }

    private static string BundleManifest(string version, params string[] bundleFiles) =>
        $$"""{"id":"{{WidgetId}}","name":"Clock","version":"{{version}}","manifestFile":"widget.json","bundleFiles":[{{string.Join(",", bundleFiles.Select(f => $"\"{f}\""))}}],"checksum":"sha256:deadbeef"}""";

    private static string WidgetJson(string version) =>
        $$"""{"id":"{{WidgetId}}","version":"{{version}}","displayName":"Clock"}""";

    private static async Task<Guid> SeedCatalogAsync(ReeveDbContext db)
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

        var storage = ProviderOver(db, onWrite: null).ForCore("widgets");
        await storage.PutBytesAsync(entry.CacheFileKeyPrefix + "bundle.js", Encoding.UTF8.GetBytes("widget();"));
        await storage.PutBytesAsync(entry.CacheFileKeyPrefix + "styles.css", Encoding.UTF8.GetBytes(".w{}"));
        await storage.PutBytesAsync(entry.CacheFileKeyPrefix + "bundle.0a1b.js", Encoding.UTF8.GetBytes("old();"));
        await storage.PutBytesAsync(entry.ManifestKey, Encoding.UTF8.GetBytes(BundleManifest("1.0.0", "bundle.js", "styles.css")));
        await storage.PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes(WidgetJson("1.0.0")));
        db.ChangeTracker.Clear();

        return repo.Id;
    }

    private static async Task<IReadOnlyList<string>> InstallationFileKeysAsync(ReeveDbContext reader) =>
        await reader.ObjectStorageObjects
            .AsNoTracking()
            .Where(o => o.Namespace == "core:widgets" && o.Key.Contains("/files/"))
            .Select(o => o.Key)
            .OrderBy(key => key)
            .ToListAsync();

    private static IObjectStorageProvider ProviderOver(ReeveDbContext db, Action<string, string>? onWrite)
    {
        IObjectStorageBackend backend = new DatabaseObjectStorageBackend(
            db, new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider), BackendCapReader.CreateForTests());

        if (onWrite is not null)
            backend = new FaultInjectingBackend(backend, onWrite);

        return TestObjectStorageProviderHelpers.CreateProvider(backend);
    }

    private static WidgetRepositoryService BuildService(
        ReeveDbContext db, IObjectStorageProvider provider, IOciArtifactClient? ociClient = null)
    {
        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        return new WidgetRepositoryService(
            db, audit, new TestClock(Now), httpClientFactory: null!, provider,
            hostPolicy: null!, credentialStore: null!, ociClient: ociClient!, ssrfGuard: null!,
            blockedEgressRecorder: null!, indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(),
            host: Reeve.Application.Versioning.HostRuntimeVersion.Current);
    }

    private sealed class FaultInjectingBackend(IObjectStorageBackend inner, Action<string, string> onWrite)
        : IObjectStorageBackend
    {
        public string Name => inner.Name;

        public long MaxObjectSizeBytes => inner.MaxObjectSizeBytes;

        public Task<ObjectMetadata?> GetMetadataAsync(string ns, string key, CancellationToken ct) =>
            inner.GetMetadataAsync(ns, key, ct);

        public Task<Stream?> OpenReadAsync(string ns, string key, CancellationToken ct) =>
            inner.OpenReadAsync(ns, key, ct);

        public Task WriteAsync(string ns, string key, Stream data, long? size, bool sensitive, CancellationToken ct)
        {
            onWrite(ns, key);
            return inner.WriteAsync(ns, key, data, size, sensitive, ct);
        }

        public Task<bool> DeleteAsync(string ns, string key, CancellationToken ct) =>
            inner.DeleteAsync(ns, key, ct);

        public IAsyncEnumerable<(string Namespace, string Key, long Size, bool Sensitive)> EnumerateAsync(
            string? ns = null, CancellationToken ct = default) =>
            inner.EnumerateAsync(ns, ct);
    }
}
