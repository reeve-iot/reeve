using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallationArtifactSnapshotTests : IDisposable
{
    private const string PluginTypeId = "zigbee2mqtt";
    private const string Version = "1.1.0";
    private const string DllAssetName = "Reeve.Plugins.Zigbee2Mqtt.dll";
    private const string OciHost = "registry.example";

    private static readonly byte[] LayerBlob = BuildTarWithRealAssembly();

    private static readonly byte[] BareAssembly = File.ReadAllBytes(RealAssemblyPath());

    private static readonly string LayerBlobDigest = Sha256Hex(LayerBlob);

    private static readonly string BareAssemblyDigest = Sha256Hex(BareAssembly);

    private readonly FakeObjectStorage storage = new();
    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager instanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly INativePluginTypeRegistrar nativeTypeRegistrar = Substitute.For<INativePluginTypeRegistrar>();
    private readonly IOciArtifactClient ociClient = Substitute.For<IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly Guid releaseId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly string pluginsRoot;

    public PluginInstallationArtifactSnapshotTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);

        pluginsRoot = Path.Combine(Path.GetTempPath(), "reeve-install-snapshot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pluginsRoot);

        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { PermissionCodes.IntegrationsManage }));

        nativeTypeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(true, PluginTypeId, null));

        ociClient.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(LayerBlob));
    }

    public void Dispose()
    {
        db.Dispose();
        try { Directory.Delete(pluginsRoot, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task The_recorded_digest_is_the_releases_and_not_the_manifests_inner_one()
    {
        SeedOciRelease();

        await CreateService().InstallAsync(actorId, repoId, InstallRequest(), CancellationToken.None);

        var record = await ReadRecordAsync();
        record.ArtifactSha256.Should().Be(LayerBlobDigest,
            "the artifact was stored under the release digest, so only that digest finds it again");
        record.ArtifactSha256.Should().NotBe(BareAssemblyDigest,
            "the manifest's own sha256 names the entry asset, which is not the object in storage");
    }

    [Fact]
    public async Task The_object_key_built_from_the_record_finds_the_stored_artifact()
    {
        SeedOciRelease();

        await CreateService().InstallAsync(actorId, repoId, InstallRequest(), CancellationToken.None);

        var record = await ReadRecordAsync();
        var stored = await storage.GetBytesAsync(PluginArtifactStore.KeyFor(record.ArtifactSha256!), CancellationToken.None);
        stored.Should().Equal(LayerBlob);
        stored.Should().NotEqual(BareAssembly,
            "a key built from the manifest's inner sha256 would have found the entry asset or nothing at all");
    }

    [Fact]
    public async Task The_record_carries_a_manifest_snapshot_describing_what_to_load()
    {
        SeedOciRelease();

        await CreateService().InstallAsync(actorId, repoId, InstallRequest(), CancellationToken.None);

        var record = await ReadRecordAsync();
        var manifest = JsonSerializer.Deserialize<JsonElement>(record.ArtifactManifestJson!);
        manifest.GetProperty("pluginTypeId").GetString().Should().Be(PluginTypeId);
        manifest.GetProperty("dllAssetName").GetString().Should().Be(DllAssetName);
        manifest.GetProperty("version").GetString().Should().Be(Version);
    }

    [Fact]
    public async Task Both_stay_readable_after_the_release_row_is_deleted()
    {
        SeedOciRelease();

        await CreateService().InstallAsync(actorId, repoId, InstallRequest(), CancellationToken.None);

        db.PluginRepositoryReleases.RemoveRange(await db.PluginRepositoryReleases.ToListAsync());
        db.PluginRepositories.RemoveRange(await db.PluginRepositories.ToListAsync());
        await db.SaveChangesAsync();
        (await db.PluginRepositoryReleases.CountAsync()).Should().Be(0, "the source the snapshot must outlive is gone");

        var record = await ReadRecordAsync();
        record.ArtifactSha256.Should().Be(LayerBlobDigest);
        record.ArtifactManifestJson.Should().NotBeNullOrWhiteSpace();
        JsonSerializer.Deserialize<JsonElement>(record.ArtifactManifestJson!)
            .GetProperty("dllAssetName").GetString().Should().Be(DllAssetName);
    }

    private async Task<PluginInstallation> ReadRecordAsync()
    {
        db.ChangeTracker.Clear();
        return await db.PluginInstallations.AsNoTracking().SingleAsync(i => i.PluginTypeId == PluginTypeId);
    }

    private static string RealAssemblyPath()
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        return Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithDuplicateId",
            "bin", config, TestBuildOutput.FixtureTargetFramework, "PluginWithDuplicateId.dll"));
    }

    private static string Sha256Hex(byte[] content)
        => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static byte[] BuildTarWithRealAssembly()
    {
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, DllAssetName);
            using var dll = File.OpenRead(RealAssemblyPath());
            entry.DataStream = dll;
            writer.WriteEntry(entry);
        }
        return output.ToArray();
    }

    private static string ManifestJson(string sha256) => $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{Version}}",
      "displayName": "Zigbee2MQTT",
      "dllAssetName": "{{DllAssetName}}",
      "sha256": "{{sha256}}"
    }
    """;

    private void SeedOciRelease()
    {
        LayerBlobDigest.Should().NotBe(BareAssemblyDigest, "a fixture whose two hashes match proves nothing here");

        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-common-plugins/{PluginTypeId}", "Zigbee2MQTT", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            releaseId, repoId, Version, DateTimeOffset.UnixEpoch, ManifestJson(BareAssemblyDigest),
            $"{OciHost}/reeve-common-plugins/{PluginTypeId}:{Version}", LayerBlobDigest,
            isYanked: false, DateTimeOffset.UnixEpoch));

        db.PluginInstances.Add(new PluginInstance(
            instanceId, PluginTypeId, "Zigbee2MQTT", isEnabled: true, DateTimeOffset.UnixEpoch));
        db.PluginGrants.Add(new PluginGrant(
            repoId, PluginTypeId, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            DateTimeOffset.UnixEpoch, installedVersion: "1.0.0"));
        db.SaveChanges();

        instanceManager.IsInstanceRunning(instanceId).Returns(true);
    }

    private InstallPluginFromRepositoryRequest InstallRequest() =>
        new(Version, "Zigbee2MQTT", AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId);

    private PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions { CustomPluginsDirectory = pluginsRoot });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [OciHost, "github.com"],
        }));
        var httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory.CreateClient(Arg.Any<string>())
            .Returns(_ => new HttpClient(new AssetHandler(BareAssembly)));
        var settingsStore = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            Substitute.For<IAuditWriter>(),
            instanceManager,
            settingsStore,
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            ociClient,
            Substitute.For<IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IWasmHotInstaller>(),
            nativeTypeRegistrar,
            new PluginLoader(
                NullLogger<PluginLoader>.Instance,
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                Options.Create(new PluginsOptions()),
                Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()), TestTypeRegistry.Create(),
                hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>())),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            Substitute.For<Reeve.Application.Versioning.ICompatibilityEnforcer>(),
            new PluginArtifactStore(storage),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            rollFleet: Substitute.For<Reeve.Application.Abstractions.IPluginRollFleetGate>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            typeActivationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private sealed class AssetHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
    }

    private sealed class FakeObjectStorage : IObjectStorage
    {
        private readonly Dictionary<string, byte[]> objects = new(StringComparer.Ordinal);

        public ObjectStorageLimits Limits { get; set; } = new(ObjectStorageLimitDefaults.DefaultDbMaxObjectSizeBytes);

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
            Store(key, data.ToArray());
            return Task.CompletedTask;
        }

        public Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default)
            => Task.FromResult<Stream?>(objects.TryGetValue(key, out var payload)
                ? new MemoryStream(payload, writable: false)
                : null);

        public async Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null, CancellationToken ct = default)
        {
            using var buffer = new MemoryStream();
            await source.CopyToAsync(buffer, ct);
            Store(key, buffer.ToArray());
        }

        public Task<bool> DeleteAsync(string key, CancellationToken ct = default)
            => Task.FromResult(objects.Remove(key));

        public async IAsyncEnumerable<string> ListKeysAsync(string? keyPrefix = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            foreach (var key in objects.Keys)
            {
                if (keyPrefix is null || key.StartsWith(keyPrefix, StringComparison.Ordinal))
                {
                    yield return key;
                }
            }
        }

        private void Store(string key, byte[] payload)
        {
            ObjectStorageKeyValidator.ValidateKey(key);
            objects[key] = payload;
        }
    }
}
