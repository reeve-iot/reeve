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

public sealed class PluginInstallArtifactPutTests : IDisposable
{
    private const string PluginTypeId = "zigbee2mqtt";
    private const string NewVersion = "1.1.0";
    private const string OldVersion = "1.0.0";
    private const string DllAssetName = "Reeve.Plugins.Zigbee2Mqtt.dll";
    private const string OciHost = "registry.example";
    private const string GitHubSlug = "acme/zigbee2mqtt";
    private const string GitHubAssetUrl =
        "https://github.com/acme/zigbee2mqtt/releases/download/v1.1.0/" + DllAssetName;

    private static readonly byte[] LayerBlob = BuildTarWithRealAssembly();

    private static readonly byte[] BareAssembly = File.ReadAllBytes(RealAssemblyPath());

    private static readonly string LayerBlobDigest = Sha256Hex(LayerBlob);

    private static readonly string BareAssemblyDigest = Sha256Hex(BareAssembly);

    private readonly List<string> order = [];
    private readonly FakeObjectStorage storage = new();
    private readonly OrderRecordingDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager instanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly INativePluginTypeRegistrar nativeTypeRegistrar = Substitute.For<INativePluginTypeRegistrar>();
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly IOciArtifactClient ociClient = Substitute.For<IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly string pluginsRoot;

    public PluginInstallArtifactPutTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new OrderRecordingDbContext(options, order);

        pluginsRoot = Path.Combine(Path.GetTempPath(), "reeve-install-artifact-put-" + Guid.NewGuid().ToString("N"));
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
    public async Task The_artifact_is_stored_BEFORE_the_installation_record_is_saved()
    {
        SeedOciRelease();

        await CreateService().InstallAsync(actorId, repoId, InstallRequest(), CancellationToken.None);

        order.Should().Equal(["artifact-put", "installation-save"],
            "a record saved first survives a put that never lands, and no replica can repair it afterwards");

        db.ChangeTracker.Clear();
        (await db.PluginInstallations.CountAsync(i => i.PluginTypeId == PluginTypeId)).Should().Be(1,
            "an ordering assertion over a save that never happened would pass for the wrong reason");
    }

    [Fact]
    public async Task The_object_stored_for_an_OCI_install_is_the_layer_blob()
    {
        SeedOciRelease();

        await CreateService().InstallAsync(actorId, repoId, InstallRequest(), CancellationToken.None);

        var stored = await new PluginArtifactStore(storage).GetAsync(LayerBlobDigest, CancellationToken.None);
        stored.Should().Equal(LayerBlob, "the bytes whose sha256 is the release digest are the blob, not any file in it");
        stored.Should().NotEqual(BareAssembly, "the extracted entrypoint hashes to something else entirely");
        LayerBlobDigest.Should().NotBe(BareAssemblyDigest);
    }

    [Fact]
    public async Task The_object_stored_for_a_non_OCI_install_is_the_downloaded_asset()
    {
        SeedGitHubRelease();

        await CreateService().InstallAsync(actorId, repoId, InstallRequest(), CancellationToken.None);

        var stored = await new PluginArtifactStore(storage).GetAsync(BareAssemblyDigest, CancellationToken.None);
        stored.Should().Equal(BareAssembly, "the file the download wrote is the artifact the release digest names");
        order.Should().Equal(["artifact-put", "installation-save"]);
    }

    [Fact]
    public async Task A_failed_put_leaves_no_installation_record()
    {
        SeedOciRelease();
        storage.FailWritesWith = () => new IOException("object storage backend is unreachable");

        var act = async () => await CreateService().InstallAsync(actorId, repoId, InstallRequest(), CancellationToken.None);

        await act.Should().ThrowAsync<IOException>();
        storage.StoredKeys.Should().BeEmpty("the write is what failed here, so nothing can have landed");
        await AssertNoInstallationRecord();
    }

    [Fact]
    public async Task A_failed_read_back_leaves_no_installation_record()
    {
        SeedOciRelease();
        storage.SwallowWrites = true;

        var act = async () => await CreateService().InstallAsync(actorId, repoId, InstallRequest(), CancellationToken.None);

        var failure = (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which;
        failure.Reason.Should().Be(PluginArtifactNotStoredException.ArtifactNotStoredReason);
        storage.PutAttempts.Should().ContainSingle("the write was attempted and returned without error");
        storage.StoredKeys.Should().BeEmpty("nothing landed, which is exactly what the read-back is there to notice");
        await AssertNoInstallationRecord();
    }

    [Fact]
    public async Task An_install_during_a_backend_migration_refuses_by_naming_the_migration()
    {
        SeedOciRelease();
        storage.FailWritesWith = () => new ObjectStorageMigrationInProgressException();

        var act = async () => await CreateService().InstallAsync(actorId, repoId, InstallRequest(), CancellationToken.None);

        var failure = (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which;
        failure.Reason.Should().Be(PluginArtifactStoreMigratingException.ArtifactStoreMigratingReason);
        failure.Message.Should().Contain("migrating between backends")
            .And.Contain("Wait for the object storage migration to finish",
                "an operator told only that the install failed goes looking for a fault in the plugin");
        failure.Message.Should().NotBe("Object storage is currently migrating between backends; writes are temporarily blocked.",
            "the raw storage message says nothing about the install it just refused");
        await AssertNoInstallationRecord();
    }

    [Fact]
    public async Task A_put_that_never_lands_is_audited_with_the_stores_own_reason()
    {
        SeedOciRelease();
        storage.SwallowWrites = true;

        var act = async () => await CreateService().InstallAsync(actorId, repoId, InstallRequest(), CancellationToken.None);
        await act.Should().ThrowAsync<PluginInstallFailedException>();

        AuditedReasons("plugin.install.failed").Should().Equal(
            [PluginArtifactNotStoredException.ArtifactNotStoredReason],
            "a generic reason tells an operator that something failed and nothing about what to change");
    }

    [Fact]
    public async Task A_put_refused_by_a_backend_migration_is_audited_with_the_migration_reason()
    {
        SeedOciRelease();
        storage.FailWritesWith = () => new ObjectStorageMigrationInProgressException();

        var act = async () => await CreateService().InstallAsync(actorId, repoId, InstallRequest(), CancellationToken.None);
        await act.Should().ThrowAsync<PluginInstallFailedException>();

        AuditedReasons("plugin.install.failed").Should().Equal(
            [PluginArtifactStoreMigratingException.ArtifactStoreMigratingReason],
            "the four refusals are four different remedies and must stay distinguishable in the trail");
    }

    private IReadOnlyList<string?> AuditedReasons(string action) => auditWriter.ReceivedCalls()
        .Select(call => call.GetArguments().FirstOrDefault())
        .OfType<Reeve.Application.Auditing.AuditEntry>()
        .Where(entry => entry.Action == action)
        .Select(entry => JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(entry.Metadata))
            .TryGetProperty("reason", out var reason) ? reason.GetString() : null)
        .ToList();

    private async Task AssertNoInstallationRecord()
    {
        db.ChangeTracker.Clear();
        (await db.PluginInstallations.CountAsync(i => i.PluginTypeId == PluginTypeId)).Should().Be(0,
            "a record whose artifact is not in object storage is the one state this ordering exists to prevent");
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

    private static string ManifestJson() => $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{NewVersion}}",
      "displayName": "Zigbee2MQTT",
      "dllAssetName": "{{DllAssetName}}",
      "sha256": "{{BareAssemblyDigest}}"
    }
    """;

    private void SeedOciRelease() => SeedRelease(
        PluginRepositoryProvider.Oci,
        $"{OciHost}/reeve-common-plugins/{PluginTypeId}",
        $"{OciHost}/reeve-common-plugins/{PluginTypeId}:{NewVersion}",
        LayerBlobDigest);

    private void SeedGitHubRelease() => SeedRelease(
        PluginRepositoryProvider.GitHub, GitHubSlug, GitHubAssetUrl, BareAssemblyDigest);

    private void SeedRelease(PluginRepositoryProvider provider, string slug, string assetUrl, string sha256)
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, slug, "Zigbee2MQTT", null, true, provider, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, NewVersion, DateTimeOffset.UnixEpoch, ManifestJson(),
            assetUrl, sha256, isYanked: false, DateTimeOffset.UnixEpoch));

        db.PluginInstances.Add(new PluginInstance(
            instanceId, PluginTypeId, "Zigbee2MQTT", isEnabled: true, DateTimeOffset.UnixEpoch));
        db.PluginGrants.Add(new PluginGrant(
            repoId, PluginTypeId, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            DateTimeOffset.UnixEpoch, installedVersion: OldVersion));
        db.SaveChanges();
        order.Clear();

        instanceManager.IsInstanceRunning(instanceId).Returns(true);
    }

    private InstallPluginFromRepositoryRequest InstallRequest() =>
        new(NewVersion, "Zigbee2MQTT", AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId);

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
            auditWriter,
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
            new OrderRecordingArtifactStore(new PluginArtifactStore(storage), order),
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

    private sealed class OrderRecordingArtifactStore(IPluginArtifactStore inner, List<string> order) : IPluginArtifactStore
    {
        public long MaxArtifactBytes => inner.MaxArtifactBytes;

        public async Task PutAsync(string digest, byte[] content, CancellationToken cancellationToken = default)
        {
            await inner.PutAsync(digest, content, cancellationToken);
            order.Add("artifact-put");
        }

        public Task<byte[]?> GetAsync(string digest, CancellationToken cancellationToken = default)
            => inner.GetAsync(digest, cancellationToken);

        public Task<DateTimeOffset?> GetLastWrittenUtcAsync(string digest, CancellationToken cancellationToken = default)
            => inner.GetLastWrittenUtcAsync(digest, cancellationToken);

        public Task<bool> DeleteAsync(string digest, CancellationToken cancellationToken = default)
            => inner.DeleteAsync(digest, cancellationToken);
    }

    private sealed class OrderRecordingDbContext(DbContextOptions<ReeveDbContext> options, List<string> order)
        : ReeveDbContext(options)
    {
        public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            if (ChangeTracker.Entries<PluginInstallation>().Any(e => e.State is EntityState.Added or EntityState.Modified))
            {
                order.Add("installation-save");
            }

            return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
    }

    private sealed class FakeObjectStorage : IObjectStorage
    {
        private readonly Dictionary<string, byte[]> objects = new(StringComparer.Ordinal);

        public List<string> PutAttempts { get; } = [];

        public IReadOnlyCollection<string> StoredKeys => objects.Keys;

        public bool SwallowWrites { get; set; }

        public Func<Exception>? FailWritesWith { get; set; }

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
            if (FailWritesWith is { } failure)
            {
                throw failure();
            }

            PutAttempts.Add(key);
            if (SwallowWrites)
            {
                return;
            }

            objects[key] = payload;
        }
    }
}
