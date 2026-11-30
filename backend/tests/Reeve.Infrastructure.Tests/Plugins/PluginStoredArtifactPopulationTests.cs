using System;
using System.Formats.Tar;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Plugins.Testing;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginStoredArtifactPopulationTests : IDisposable
{
    private const string PluginTypeId = "zigbee2mqtt";
    private const string Version = "1.1.0";
    private const string ModuleAssetName = "plugin.wasm";
    private const string AbiVersion = "1.0.0";
    private const string OciHost = "registry.example";
    private const string GitHubSlug = "acme/zigbee2mqtt";
    private const string GitHubAssetUrl =
        "https://github.com/acme/zigbee2mqtt/releases/download/v1.1.0/" + ModuleAssetName;

    private static readonly byte[] Module = WasmModule(0x11);
    private static readonly byte[] OtherModule = WasmModule(0x22);
    private static readonly byte[] LayerBlob = TarWith(ModuleAssetName, Module);
    private static readonly string ModuleDigest = Sha256Hex(Module);
    private static readonly string OtherModuleDigest = Sha256Hex(OtherModule);
    private static readonly string LayerBlobDigest = Sha256Hex(LayerBlob);

    private readonly TestPluginArtifactStore store = new();
    private readonly ReeveDbContext db;
    private readonly IOciArtifactClient ociClient = Substitute.For<IOciArtifactClient>();
    private readonly IClusterMutexProvider lockProvider = Substitute.For<IClusterMutexProvider>();
    private readonly CountingAssetHandler assetHandler = new(Module);
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly string pluginsRoot;

    public PluginStoredArtifactPopulationTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        pluginsRoot = Path.Combine(Path.GetTempPath(), "reeve-populate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pluginsRoot);

        ociClient.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(LayerBlob));
        ociClient.ClearReceivedCalls();
    }

    public void Dispose()
    {
        db.Dispose();
        assetHandler.Dispose();
        try { Directory.Delete(pluginsRoot, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Stores_the_layer_blob_an_oci_record_names()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest), OciReference());
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));

        var stored = await PopulateAsync();

        stored.Should().BeTrue();
        (await store.GetAsync(LayerBlobDigest)).Should().Equal(LayerBlob);
    }

    [Fact]
    public async Task Leaves_this_replica_s_install_root_untouched()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest), OciReference());
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));

        await PopulateAsync();

        Directory.GetFileSystemEntries(pluginsRoot).Should().BeEmpty();
    }

    [Fact]
    public async Task Stores_nothing_when_the_cluster_already_holds_the_object()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest), OciReference());
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        await store.PutAsync(LayerBlobDigest, LayerBlob);

        var stored = await PopulateAsync();

        stored.Should().BeFalse();
        await ociClient.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task Stores_nothing_for_a_record_that_names_no_digest()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest), OciReference());
        SeedInstallation(Version, artifactSha256: null, artifactManifestJson: null);

        var stored = await PopulateAsync();

        stored.Should().BeFalse();
        await ociClient.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task Stores_the_local_entry_asset_with_no_source_at_all()
    {
        SeedRepository(PluginRepositoryProvider.GitHub, GitHubSlug);
        SeedRelease(Version, ModuleDigest, ManifestJson(Version, ModuleDigest), GitHubAssetUrl);
        SeedInstallation(Version, ModuleDigest, ManifestJson(Version, ModuleDigest));
        WriteLocalArtifact(Module);
        await RemoveRepositoryAndReleasesAsync();

        var stored = await PopulateAsync();

        stored.Should().BeTrue();
        (await store.GetAsync(ModuleDigest)).Should().Equal(Module);
        assetHandler.Requests.Should().Be(0);
    }

    [Fact]
    public async Task Re_downloads_when_the_local_entry_asset_does_not_hash_to_the_recorded_digest()
    {
        SeedRepository(PluginRepositoryProvider.GitHub, GitHubSlug);
        SeedRelease(Version, ModuleDigest, ManifestJson(Version, ModuleDigest), GitHubAssetUrl);
        SeedInstallation(Version, ModuleDigest, ManifestJson(Version, ModuleDigest));
        WriteLocalArtifact(OtherModule);

        var stored = await PopulateAsync();

        stored.Should().BeTrue();
        (await store.GetAsync(ModuleDigest)).Should().Equal(Module);
        assetHandler.Requests.Should().Be(1);
    }

    [Fact]
    public async Task Stores_nothing_when_the_release_row_names_a_different_artifact()
    {
        SeedRepository(PluginRepositoryProvider.GitHub, GitHubSlug);
        SeedRelease(Version, OtherModuleDigest, ManifestJson(Version, OtherModuleDigest), GitHubAssetUrl);
        SeedInstallation(Version, ModuleDigest, ManifestJson(Version, ModuleDigest));

        var stored = await PopulateAsync();

        stored.Should().BeFalse();
        (await store.GetAsync(ModuleDigest)).Should().BeNull();
        assetHandler.Requests.Should().Be(0);
    }

    [Fact]
    public async Task Stores_nothing_while_another_install_of_the_same_identity_holds_the_lock()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest), OciReference());
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        lockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IClusterMutex?>(null));

        var stored = await PopulateAsync();

        stored.Should().BeFalse();
        (await store.GetAsync(LayerBlobDigest)).Should().BeNull();
    }

    [Fact]
    public async Task Stores_nothing_when_the_lock_was_lost_before_the_put()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest), OciReference());
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        var held = Substitute.For<IClusterMutex>();
        held.Lost.Returns(new CancellationToken(true));
        lockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IClusterMutex?>(held));

        var stored = await PopulateAsync();

        stored.Should().BeFalse();
        (await store.GetAsync(LayerBlobDigest)).Should().BeNull();
    }

    [Fact]
    public async Task Stores_nothing_when_the_record_stopped_naming_the_digest_before_the_lock_was_held()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest), OciReference());
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        lockProvider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                UninstallTheRecord();
                return Task.FromResult<IClusterMutex?>(Substitute.For<IClusterMutex>());
            });

        var stored = await PopulateAsync();

        stored.Should().BeFalse();
        (await store.GetAsync(LayerBlobDigest)).Should().BeNull();
    }

    [Fact]
    public async Task Stores_nothing_for_an_oci_record_whose_repository_is_gone()
    {
        SeedRepository(PluginRepositoryProvider.Oci, OciSlug());
        SeedRelease(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest), OciReference());
        SeedInstallation(Version, LayerBlobDigest, ManifestJson(Version, ModuleDigest));
        WriteLocalArtifact(Module);
        await RemoveRepositoryAndReleasesAsync();

        var stored = await PopulateAsync();

        stored.Should().BeFalse();
        (await store.GetAsync(LayerBlobDigest)).Should().BeNull();
        await ociClient.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    private Task<bool> PopulateAsync()
        => CreateService().TryPopulateStoredArtifactAsync(repoId, Version, CancellationToken.None);

    private static string OciSlug() => $"{OciHost}/reeve-common-plugins/{PluginTypeId}";

    private static string OciReference() => $"{OciSlug()}:{Version}";

    private void WriteLocalArtifact(byte[] module)
    {
        var directory = Path.Combine(pluginsRoot, repoId.ToString("D"), Version);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, ModuleAssetName), module);
        File.WriteAllText(
            Path.Combine(directory, InstalledPluginManifest.FileName), ManifestJson(Version, ModuleDigest));
    }

    private void SeedRepository(PluginRepositoryProvider provider, string slug)
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, slug, "Zigbee2MQTT", null, true, provider, actorId, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    private void SeedRelease(string version, string sha256, string manifestJson, string assetUrl)
    {
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, version, DateTimeOffset.UnixEpoch, manifestJson,
            assetUrl, sha256, isYanked: false, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    private void SeedInstallation(string version, string? artifactSha256, string? artifactManifestJson)
    {
        var installation = new PluginInstallation(repoId, PluginTypeId, version, actorId, DateTimeOffset.UnixEpoch);
        installation.SetSignature(SignatureStatus.Unsigned, null);
        installation.SetArtifactSnapshot(artifactSha256, artifactManifestJson);
        db.PluginInstallations.Add(installation);
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    private void UninstallTheRecord()
    {
        db.PluginInstallations.RemoveRange(db.PluginInstallations);
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    private async Task RemoveRepositoryAndReleasesAsync()
    {
        db.PluginRepositoryReleases.RemoveRange(await db.PluginRepositoryReleases.ToListAsync());
        db.PluginRepositories.RemoveRange(await db.PluginRepositories.ToListAsync());
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static string Sha256Hex(byte[] content)
        => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    private static byte[] WasmModule(byte filler)
    {
        var module = new byte[72];
        module[0] = 0x00; module[1] = 0x61; module[2] = 0x73; module[3] = 0x6D;
        module[4] = 0x01; module[5] = 0x00; module[6] = 0x00; module[7] = 0x00;
        Array.Fill(module, filler, 8, module.Length - 8);
        return module;
    }

    private static byte[] TarWith(string entryName, byte[] content)
    {
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, entryName)
            {
                DataStream = new MemoryStream(content, writable: false),
            });
        }
        return output.ToArray();
    }

    private static string ManifestJson(string version, string sha256) => $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{version}}",
      "displayName": "Zigbee2MQTT",
      "loader": "wasm",
      "moduleAssetName": "{{ModuleAssetName}}",
      "abiVersion": "{{AbiVersion}}",
      "sha256": "{{sha256}}"
    }
    """;

    private PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions { CustomPluginsDirectory = pluginsRoot });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [OciHost, "github.com"],
        }));
        var httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory.CreateClient(Arg.Any<string>())
            .Returns(_ => new HttpClient(assetHandler, disposeHandler: false));
        var settingsStore = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            db,
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance);

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            Substitute.For<IAuthorizationService>(),
            Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            settingsStore,
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            lockProvider,
            pluginsOptions,
            new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            ociClient,
            Substitute.For<IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IWasmHotInstaller>(),
            Substitute.For<INativePluginTypeRegistrar>(),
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
            store,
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

    private sealed class CountingAssetHandler(byte[] payload) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        }
    }
}
