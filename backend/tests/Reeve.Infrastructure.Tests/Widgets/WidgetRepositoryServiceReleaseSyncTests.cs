using System.Formats.Tar;
using System.Runtime.CompilerServices;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Application.Repositories;
using Reeve.Application.Widgets;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Widgets;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.Widgets;

public sealed class WidgetRepositoryServiceReleaseSyncTests : IDisposable
{
    private const string GitHubUrl = "https://github.com/acme/clock";
    private const string GitLabUrl = "https://gitlab.example.com/acme/clock";

    private static readonly byte[] Bundle = Encoding.UTF8.GetBytes("export const clock = 1;\n");

    private readonly ReeveDbContext db;
    private readonly Guid userId = Guid.NewGuid();
    private readonly List<string> requested = [];
    private readonly Dictionary<string, Func<HttpResponseMessage>> routes = new();
    private readonly InMemoryObjectStorageProvider storage = new();

    public WidgetRepositoryServiceReleaseSyncTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
    }

    public void Dispose() => db.Dispose();

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private WidgetRepository AddRepository(string url, WidgetTrustLevel trust = WidgetTrustLevel.Verified, string name = "clock")
    {
        var repo = new WidgetRepository(Guid.NewGuid(), name, url, "main", "/", null, true, trust, userId,
            DateTimeOffset.UnixEpoch, provider: WidgetRepositoryProvider.Release);
        db.WidgetRepositories.Add(repo);
        db.SaveChanges();
        return repo;
    }

    private WidgetRepositoryService Service()
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new Handler(request =>
        {
            var url = request.RequestUri!.ToString();
            requested.Add(url);
            return routes.TryGetValue(url, out var route) ? route() : new HttpResponseMessage(HttpStatusCode.NotFound);
        })));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        return new(
            db: db, auditWriter: Substitute.For<IAuditWriter>(), clock: clock, httpClientFactory: factory,
            objectStorageProvider: storage, hostPolicy: null!, credentialStore: Substitute.For<IRepositoryCredentialStore>(),
            ociClient: null!, ssrfGuard: null!, blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(),
            indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(), capabilities: DeploymentCapabilities.All);
    }

    private static byte[] WidgetTar(string version, string tags = "[]", string description = "A clock", string name = "Clock", bool withManifest = true)
    {
        var checksum = Convert.ToHexString(SHA256.HashData(Bundle)).ToLowerInvariant();
        var manifest = $$"""
        {"id":"clock","name":"{{name}}","version":"{{version}}","description":"{{description}}","tags":{{tags}},"manifestFile":"widget.json","bundleFiles":["clock.js"],"checksum":"sha256:{{checksum}}"}
        """;
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            if (withManifest)
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "reeve-widget.json") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(manifest)) });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "widget.json") { DataStream = new MemoryStream("{}"u8.ToArray()) });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "clock.js") { DataStream = new MemoryStream(Bundle) });
        }

        return output.ToArray();
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Bytes(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private static string GitHubRelease(string tag, params string[] assetNames) =>
        $$"""{"tag_name":"{{tag}}","assets":[{{string.Join(",", assetNames.Select(n => $$"""{"name":"{{n}}","url":"https://assets.example/{{tag}}/{{n}}"}"""))}}]}""";

    private async Task SyncAsync(WidgetRepository repo)
    {
        await Service().SyncRepositoryInternalAsync(repo, CancellationToken.None);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task The_newest_semantic_version_with_a_tar_asset_is_the_one_synchronised()
    {
        var repo = AddRepository(GitHubUrl);
        routes["https://api.github.com/repos/acme/clock/releases?per_page=30"] = () => Json(
            $"[{GitHubRelease("v1.9.0", "clock.tar")},{GitHubRelease("v1.10.0", "clock.tar.gz")},{GitHubRelease("v2.0.0", "clock.zip")},{GitHubRelease("v1.2.0", "clock.tgz")}]");
        routes["https://assets.example/v1.10.0/clock.tar.gz"] = () => Bytes(WidgetTar("1.10.0"));

        await SyncAsync(repo);

        repo.LastCommitSha.Should().Be("v1.10.0");
        repo.LastSyncStatus.Should().Be(WidgetSyncStatus.Success);
        (await db.WidgetCacheEntries.SingleAsync()).Version.Should().Be("1.10.0");
        requested.Should().Contain("https://assets.example/v1.10.0/clock.tar.gz");
    }

    [Fact]
    public async Task A_release_with_a_version_that_is_not_semantic_never_displaces_a_semantic_one()
    {
        var repo = AddRepository(GitHubUrl);
        routes["https://api.github.com/repos/acme/clock/releases?per_page=30"] = () => Json(
            $"[{GitHubRelease("nightly", "clock.tar")},{GitHubRelease("v1.0.0", "clock.tar")},{GitHubRelease("preview", "clock.tar")}]");
        routes["https://assets.example/v1.0.0/clock.tar"] = () => Bytes(WidgetTar("1.0.0"));

        await SyncAsync(repo);

        repo.LastCommitSha.Should().Be("v1.0.0");
    }

    [Fact]
    public async Task A_gitlab_release_is_read_from_its_project_releases_api_and_its_asset_link_downloaded()
    {
        var repo = AddRepository(GitLabUrl);
        routes["https://gitlab.example.com/api/v4/projects/acme%2Fclock/releases"] = () => Json(
            """[{"tag_name":"v3.0.0","assets":{"links":[{"name":"notes.txt","url":"https://assets.example/notes"},{"name":"clock.tar.gz","url":"https://assets.example/plain","direct_asset_url":"https://assets.example/direct"}]}}]""");
        routes["https://assets.example/direct"] = () => Bytes(WidgetTar("3.0.0"));

        await SyncAsync(repo);

        repo.LastCommitSha.Should().Be("v3.0.0");
        (await db.WidgetCacheEntries.SingleAsync()).Version.Should().Be("3.0.0");
    }

    [Fact]
    public async Task A_gitlab_asset_link_without_a_direct_url_falls_back_to_its_plain_url()
    {
        var repo = AddRepository(GitLabUrl);
        routes["https://gitlab.example.com/api/v4/projects/acme%2Fclock/releases"] = () => Json(
            """[{"tag_name":"v3.0.0","assets":{"links":[{"name":"clock.tar","url":"https://assets.example/plain"}]}}]""");
        routes["https://assets.example/plain"] = () => Bytes(WidgetTar("3.0.0"));

        await SyncAsync(repo);

        repo.LastCommitSha.Should().Be("v3.0.0");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"tag_name":"v1.0.0","assets":[{"name":"clock.zip","url":"https://assets.example/z"}]}]""")]
    [InlineData("""[{"tag_name":"v1.0.0"}]""")]
    [InlineData("""[{"tag_name":"","assets":[{"name":"clock.tar","url":"https://assets.example/t"}]}]""")]
    [InlineData("""{"message":"rate limited"}""")]
    public async Task A_repository_without_a_usable_release_syncs_successfully_and_publishes_nothing(string releases)
    {
        var repo = AddRepository(GitHubUrl);
        routes["https://api.github.com/repos/acme/clock/releases?per_page=30"] = () => Json(releases);

        await SyncAsync(repo);

        repo.LastSyncStatus.Should().Be(WidgetSyncStatus.Success);
        (await db.WidgetCacheEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_releases_api_that_refuses_the_request_syncs_successfully_and_publishes_nothing()
    {
        var repo = AddRepository(GitHubUrl);

        await SyncAsync(repo);

        repo.LastSyncStatus.Should().Be(WidgetSyncStatus.Success);
        (await db.WidgetCacheEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_repository_url_without_an_owner_and_a_name_syncs_successfully_without_calling_out()
    {
        var repo = AddRepository("https://github.com/acme");

        await SyncAsync(repo);

        repo.LastSyncStatus.Should().Be(WidgetSyncStatus.Success);
        requested.Should().BeEmpty();
    }

    [Fact]
    public async Task An_asset_without_the_widget_manifest_fails_the_sync_and_records_the_error()
    {
        var repo = AddRepository(GitHubUrl);
        routes["https://api.github.com/repos/acme/clock/releases?per_page=30"] = () => Json($"[{GitHubRelease("v1.0.0", "clock.tar")}]");
        routes["https://assets.example/v1.0.0/clock.tar"] = () => Bytes(WidgetTar("1.0.0", withManifest: false));

        var act = () => Service().SyncRepositoryInternalAsync(repo, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidWidgetManifestException>();
        repo.LastSyncStatus.Should().Be(WidgetSyncStatus.Error);
    }

    private async Task<WidgetRepository> SyncedAsync(string version, string tags, string description, string name, WidgetTrustLevel trust = WidgetTrustLevel.Verified, string repoName = "clock")
    {
        var repo = AddRepository($"https://github.com/acme/{repoName}", trust, repoName);
        routes[$"https://api.github.com/repos/acme/{repoName}/releases?per_page=30"] = () => Json($"[{GitHubRelease("v" + version, "clock.tar")}]");
        routes[$"https://assets.example/v{version}/clock.tar"] = () => Bytes(WidgetTar(version, tags, description, name));
        await SyncAsync(repo);
        return repo;
    }

    [Theory]
    [InlineData("climate", null, 1)]
    [InlineData("CLIMATE", null, 1)]
    [InlineData("lighting", null, 0)]
    [InlineData(null, "Wall", 1)]
    [InlineData(null, "temperature", 1)]
    [InlineData(null, "absent", 0)]
    [InlineData("climate", "absent", 0)]
    public async Task Listing_widgets_keeps_those_matching_both_the_tag_and_the_search_text(string? tag, string? search, int expected)
    {
        await SyncedAsync("1.0.0", """["climate"]""", "Shows the temperature", "Wall display");

        var listed = await Service().ListWidgetsAsync(tag, null, null, search);

        listed.Should().HaveCount(expected);
    }

    [Fact]
    public async Task Listing_widgets_skips_those_without_any_tag_when_a_tag_is_requested()
    {
        await SyncedAsync("1.0.0", "null", "Plain", "Plain");

        (await Service().ListWidgetsAsync("climate", null, null, null)).Should().BeEmpty();
        (await Service().ListWidgetsAsync(null, null, null, null)).Should().ContainSingle().Which.Tags.Should().BeEmpty();
    }

    [Fact]
    public async Task Listing_widgets_narrows_by_repository_and_trust_level()
    {
        var verified = await SyncedAsync("1.0.0", "[]", "d", "n", WidgetTrustLevel.Verified, "clock");
        await SyncedAsync("1.0.0", "[]", "d", "n", WidgetTrustLevel.Community, "other");

        (await Service().ListWidgetsAsync(null, null, null, null)).Should().HaveCount(2);
        (await Service().ListWidgetsAsync(null, verified.Id, null, null)).Should().ContainSingle().Which.RepositoryId.Should().Be(verified.Id);
        (await Service().ListWidgetsAsync(null, null, "community", null)).Should().ContainSingle().Which.RepositoryName.Should().Be("other");
        (await Service().ListWidgetsAsync(null, null, "not-a-level", null)).Should().HaveCount(2);
    }

    [Fact]
    public async Task Listing_widgets_flags_an_update_only_when_the_installed_version_differs_from_the_cached_one()
    {
        var repo = await SyncedAsync("1.0.0", "[]", "d", "n");
        await Service().InstallWidgetAsync(userId, repo.Id, "clock");

        var installed = (await Service().ListWidgetsAsync(null, null, null, null)).Single();
        installed.InstalledVersion.Should().Be("1.0.0");
        installed.UpdateAvailable.Should().BeFalse();

        routes["https://api.github.com/repos/acme/clock/releases?per_page=30"] = () => Json($"[{GitHubRelease("v1.1.0", "clock.tar")}]");
        routes["https://assets.example/v1.1.0/clock.tar"] = () => Bytes(WidgetTar("1.1.0"));
        await SyncAsync(repo);

        var outdated = (await Service().ListWidgetsAsync(null, null, null, null)).Single();
        outdated.InstalledVersion.Should().Be("1.0.0");
        outdated.UpdateAvailable.Should().BeTrue();
    }

    [Fact]
    public async Task Listing_widgets_omits_an_entry_whose_stored_manifest_is_unreadable()
    {
        var repo = await SyncedAsync("1.0.0", "[]", "d", "n");
        var entry = await db.WidgetCacheEntries.SingleAsync();
        await storage.ForCore("widgets").PutBytesAsync(entry.ManifestKey, "not json"u8.ToArray(), options: null, CancellationToken.None);

        (await Service().ListWidgetsAsync(null, repo.Id, null, null)).Should().BeEmpty();
    }

    [Fact]
    public async Task Listing_widgets_omits_an_entry_whose_stored_manifest_is_gone()
    {
        var repo = await SyncedAsync("1.0.0", "[]", "d", "n");
        var entry = await db.WidgetCacheEntries.SingleAsync();
        await storage.ForCore("widgets").DeleteAsync(entry.ManifestKey, CancellationToken.None);

        (await Service().ListWidgetsAsync(null, repo.Id, null, null)).Should().BeEmpty();
    }

    private sealed class InMemoryObjectStorageProvider : IObjectStorageProvider
    {
        private readonly InMemoryObjectStorage shared = new();

        public IObjectStorage ForPluginType(string pluginTypeId) => shared;

        public IObjectStorage ForCore(string subsystem) => shared;
    }

    private sealed class InMemoryObjectStorage : IObjectStorage
    {
        private readonly Dictionary<string, byte[]> objects = new(StringComparer.Ordinal);

        public ObjectStorageLimits Limits { get; } = new(ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes);

        public Task<bool> ExistsAsync(string key, CancellationToken ct = default)
            => Task.FromResult(objects.ContainsKey(key));

        public Task<ObjectMetadata?> GetMetadataAsync(string key, CancellationToken ct = default)
            => Task.FromResult<ObjectMetadata?>(objects.TryGetValue(key, out var payload)
                ? new ObjectMetadata(key, payload.LongLength, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
                : null);

        public Task<byte[]?> GetBytesAsync(string key, CancellationToken ct = default)
            => Task.FromResult<byte[]?>(objects.TryGetValue(key, out var payload) ? payload : null);

        public Task PutBytesAsync(string key, ReadOnlyMemory<byte> data, PutOptions? options = null, CancellationToken ct = default)
        {
            objects[key] = data.ToArray();
            return Task.CompletedTask;
        }

        public Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default)
            => Task.FromResult<Stream?>(objects.TryGetValue(key, out var payload) ? new MemoryStream(payload, writable: false) : null);

        public async Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null, CancellationToken ct = default)
        {
            using var buffer = new MemoryStream();
            await source.CopyToAsync(buffer, ct);
            objects[key] = buffer.ToArray();
        }

        public Task<bool> DeleteAsync(string key, CancellationToken ct = default)
            => Task.FromResult(objects.Remove(key));

        public async IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            foreach (var key in objects.Keys.ToList())
            {
                if (keyPrefix is null || key.StartsWith(keyPrefix, StringComparison.Ordinal))
                    yield return key;
            }
        }
    }
}
