using System.Formats.Tar;
using System.Runtime.CompilerServices;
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
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Widgets;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.Widgets;

public sealed class WidgetRepositoryServiceChecksumTests : IDisposable
{
    private const string Url = "registry.example/reeve/reeve-widgets/climate-comfort";
    private const string Tag = "1.0.1";
    private const string LayerDigest = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private const string ManifestDigest = "sha256:2222222222222222222222222222222222222222222222222222222222222222";

    private static readonly byte[] BundleA = Encoding.UTF8.GetBytes("export const a = 1;\n");
    private static readonly byte[] BundleB = Encoding.UTF8.GetBytes("export const b = 2;\n");

    private readonly ReeveDbContext db;
    private readonly IOciArtifactClient ociClient = Substitute.For<IOciArtifactClient>();
    private readonly InMemoryObjectStorageProvider storage = new();
    private readonly WidgetRepository repo;
    private readonly Guid userId = Guid.NewGuid();

    public WidgetRepositoryServiceChecksumTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        repo = new WidgetRepository(Guid.NewGuid(), "climate-comfort", Url, "main", "/", null, true, WidgetTrustLevel.Verified,
            userId, DateTimeOffset.UnixEpoch);
        db.WidgetRepositories.Add(repo);
        db.SaveChanges();

        ociClient.ListTagsAsync(Url, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new[] { Tag });
    }

    public void Dispose() => db.Dispose();

    private static string Sha256Of(params byte[][] parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in parts)
            hash.AppendData(part);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static byte[] Layer(params (string Name, byte[] Content)[] files)
    {
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            foreach (var (name, content) in files)
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(content) });
        }

        return output.ToArray();
    }

    private void RegistryServes(string checksum, string[] bundleFiles, byte[] layer)
    {
        var config = $$"""
        {"id":"climate-comfort","name":"Climate comfort","version":"1.0.1","manifestFile":"widget.json","bundleFiles":[{{string.Join(",", bundleFiles.Select(f => $"\"{f}\""))}}],"checksum":"{{checksum}}"}
        """;
        ociClient.GetPluginDescriptorAsync($"{Url}:{Tag}", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new OciPluginDescriptor(Encoding.UTF8.GetBytes(config), "application/json",
                LayerDigest, "application/vnd.reeve.widget.layer.v1.tar", ManifestDigest));
        ociClient.PullBlobAsync($"{Url}:{Tag}", LayerDigest, Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(layer);
    }

    private WidgetRepositoryService Service()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        return new(
            db: db, auditWriter: Substitute.For<IAuditWriter>(), clock: clock, httpClientFactory: null!,
            objectStorageProvider: storage, hostPolicy: null!, credentialStore: Substitute.For<IRepositoryCredentialStore>(),
            ociClient: ociClient, ssrfGuard: null!, blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(),
            indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(), capabilities: DeploymentCapabilities.All, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), host: Reeve.Application.Versioning.HostRuntimeVersion.Current);
    }

    private async Task<WidgetCacheEntry> SyncAsync()
    {
        await Service().SyncRepositoryInternalAsync(repo, CancellationToken.None);
        await db.SaveChangesAsync();
        return await db.WidgetCacheEntries.AsNoTracking().SingleAsync();
    }

    private static byte[] TwoFileLayer() => Layer(("widget.json", "{}"u8.ToArray()), ("a.js", BundleA), ("b.js", BundleB));

    [Theory]
    [InlineData("sha256:")]
    [InlineData("")]
    public async Task A_checksum_over_the_bundle_files_in_declaration_order_is_not_tampered(string prefix)
    {
        RegistryServes(prefix + Sha256Of(BundleA, BundleB), ["a.js", "b.js"], TwoFileLayer());

        var entry = await SyncAsync();

        entry.IsTampered.Should().BeFalse();
        entry.Checksum.Should().Be(LayerDigest);
        var install = await Service().InstallWidgetAsync(userId, repo.Id, "climate-comfort");
        install.WidgetId.Should().Be("climate-comfort");
    }

    [Fact]
    public async Task The_hex_digits_of_the_checksum_are_compared_case_insensitively()
    {
        RegistryServes("SHA256:" + Sha256Of(BundleA, BundleB).ToUpperInvariant(), ["a.js", "b.js"], TwoFileLayer());

        var entry = await SyncAsync();

        entry.IsTampered.Should().BeFalse();
    }

    [Fact]
    public async Task A_checksum_that_does_not_match_the_bundle_marks_the_entry_tampered_and_blocks_install()
    {
        RegistryServes("sha256:" + Sha256Of(BundleA), ["a.js", "b.js"], TwoFileLayer());

        var entry = await SyncAsync();

        entry.IsTampered.Should().BeTrue();
        var act = () => Service().InstallWidgetAsync(userId, repo.Id, "climate-comfort");
        await act.Should().ThrowAsync<WidgetTamperedOrUnavailableException>();
    }

    [Fact]
    public async Task A_tampered_entry_serves_neither_its_runtime_nor_its_files_for_a_preview()
    {
        RegistryServes("sha256:" + Sha256Of(BundleA), ["a.js", "b.js"], TwoFileLayer());
        (await SyncAsync()).IsTampered.Should().BeTrue();

        (await Service().GetInstalledRuntimeFromCacheAsync(repo.Id, "climate-comfort")).Should().BeNull();
        (await Service().GetCacheFileAsync(repo.Id, "climate-comfort", "a.js")).Should().BeNull();
    }

    [Fact]
    public async Task An_intact_entry_serves_its_runtime_and_files_for_a_preview()
    {
        RegistryServes("sha256:" + Sha256Of(BundleA, BundleB), ["a.js", "b.js"], TwoFileLayer());
        await SyncAsync();

        (await Service().GetInstalledRuntimeFromCacheAsync(repo.Id, "climate-comfort")).Should().NotBeNull();
        (await Service().GetCacheFileAsync(repo.Id, "climate-comfort", "a.js"))!.Content.Should().Equal(BundleA);
    }

    [Fact]
    public async Task A_tampered_newer_version_is_not_offered_as_an_update()
    {
        RegistryServes("sha256:" + Sha256Of(BundleA, BundleB), ["a.js", "b.js"], TwoFileLayer());
        await SyncAsync();
        await Service().InstallWidgetAsync(userId, repo.Id, "climate-comfort");
        var entry = await db.WidgetCacheEntries.SingleAsync();
        entry.Update("2.0.0", entry.Checksum, isTampered: true, DateTimeOffset.UnixEpoch);
        await db.SaveChangesAsync();

        (await Service().CheckForUpdatesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_checksum_over_the_files_in_another_order_is_tampered()
    {
        RegistryServes("sha256:" + Sha256Of(BundleB, BundleA), ["a.js", "b.js"], TwoFileLayer());

        var entry = await SyncAsync();

        entry.IsTampered.Should().BeTrue();
    }

    [Fact]
    public async Task A_resync_whose_checksum_matches_clears_the_tampered_flag()
    {
        RegistryServes("sha256:" + Sha256Of(BundleA), ["a.js", "b.js"], TwoFileLayer());
        (await SyncAsync()).IsTampered.Should().BeTrue();

        RegistryServes("sha256:" + Sha256Of(BundleA, BundleB), ["a.js", "b.js"], TwoFileLayer());
        var entry = await SyncAsync();

        entry.IsTampered.Should().BeFalse();
        await Service().InstallWidgetAsync(userId, repo.Id, "climate-comfort");
    }

    [Fact]
    public async Task A_declared_bundle_file_missing_from_the_layer_is_a_sync_error_not_a_tampered_entry()
    {
        RegistryServes("sha256:" + Sha256Of(BundleA, BundleB), ["a.js", "b.js"],
            Layer(("widget.json", "{}"u8.ToArray()), ("a.js", BundleA)));

        var act = () => Service().SyncRepositoryInternalAsync(repo, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidWidgetManifestException>();
        (await db.WidgetCacheEntries.CountAsync()).Should().Be(0);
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
