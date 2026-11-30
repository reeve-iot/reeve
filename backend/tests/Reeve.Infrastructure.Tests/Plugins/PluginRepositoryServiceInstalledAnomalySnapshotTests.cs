using System.Formats.Tar;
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
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Workloads.Testing;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceInstalledAnomalySnapshotTests : IDisposable
{
    private const string PluginTypeId = "zigbee2mqtt";
    private const string PriorVersion = "1.0.0";
    private const string NewVersion = "2.0.0";
    private const string DllAssetName = "Reeve.Plugins.Zigbee2Mqtt.dll";
    private const string ModuleAssetName = "zigbee2mqtt.wasm";
    private const string LayerDigest = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly Reeve.Application.Repositories.IOciArtifactClient ociClient =
        Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly string pluginsRoot;

    private static readonly string CandidateManifestJson = $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{NewVersion}}",
      "displayName": "Zigbee2MQTT",
      "dllAssetName": "{{DllAssetName}}",
      "sha256": "{{PluginFixtureEntry.Sha256}}"
    }
    """;

    public PluginRepositoryServiceInstalledAnomalySnapshotTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        pluginsRoot = Path.Combine(Path.GetTempPath(), "reeve-anomaly-snapshot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pluginsRoot);

        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { PermissionCodes.IntegrationsManage }));

        ociClient.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(BuildTarWithRealAssembly()));
    }

    public void Dispose()
    {
        db.Dispose();
        try { Directory.Delete(pluginsRoot, recursive: true); } catch (IOException) { }
    }

    private static byte[] BuildTarWithRealAssembly()
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var realAssemblyPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithDuplicateId",
            "bin", config, TestBuildOutput.FixtureTargetFramework, "PluginWithDuplicateId.dll"));
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, DllAssetName);
            using var dll = File.OpenRead(realAssemblyPath);
            entry.DataStream = dll;
            writer.WriteEntry(entry);
        }
        return output.ToArray();
    }

    private void WritePriorWasmInstall(string pluginTypeIdOnDisk)
    {
        var dir = Path.Combine(pluginsRoot, repoId.ToString("D"), PriorVersion);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{pluginTypeIdOnDisk}}",
              "version": "{{PriorVersion}}",
              "displayName": "Zigbee2MQTT",
              "loader": "wasm",
              "moduleAssetName": "{{ModuleAssetName}}",
              "abiVersion": "1.0.0",
              "sha256": "1111111111111111111111111111111111111111111111111111111111111111"
            }
            """);
    }

    private void SeedInstalledWithNoInstance(string installedTypeId)
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-common-plugins/{PluginTypeId}", "Zigbee2MQTT", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, NewVersion, DateTimeOffset.UnixEpoch, CandidateManifestJson,
            $"{OciHost}/reeve-common-plugins/{PluginTypeId}:{NewVersion}", LayerDigest,
            isYanked: false, DateTimeOffset.UnixEpoch));
        db.PluginInstallations.Add(new PluginInstallation(
            repoId, installedTypeId, PriorVersion, actorId, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions { CustomPluginsDirectory = pluginsRoot });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [OciHost],
        }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        var settingsStore = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            HostModuleStore.ConsentStore(db),
            authz,
            Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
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
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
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
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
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

    private Task<InstallPluginFromRepositoryResponse> InstallAsync() =>
        CreateService().InstallAsync(
            actorId, repoId,
            new InstallPluginFromRepositoryRequest(NewVersion, "Zigbee2MQTT",
                AcknowledgedAnomalies: new[] { PluginAnomalyCodes.UnsignedInstall }),
            CancellationToken.None);

    [Fact]
    public async Task An_update_of_an_installed_type_with_no_instance_row_still_raises_the_loader_switch()
    {
        WritePriorWasmInstall(PluginTypeId);
        SeedInstalledWithNoInstance(PluginTypeId);
        (await db.PluginInstances.CountAsync()).Should().Be(0, "installed with zero instances is an ordinary state");

        var act = async () => await InstallAsync();

        var thrown = await act.Should().ThrowAsync<PluginInstallRequiresConfirmationException>(
            "a wasm to native replacement is a trust-model change no operator has confirmed");
        thrown.Which.Anomalies.Select(a => a.Code).Should().Contain(PluginAnomalyCodes.LoaderChanged);
    }

    [Fact]
    public async Task A_case_variant_installation_record_still_matches_the_prior_version_on_disk()
    {
        WritePriorWasmInstall(PluginTypeId);
        SeedInstalledWithNoInstance("Zigbee2MQTT");

        var act = async () => await InstallAsync();

        var thrown = await act.Should().ThrowAsync<PluginInstallRequiresConfirmationException>();
        thrown.Which.Anomalies.Select(a => a.Code).Should().Contain(PluginAnomalyCodes.LoaderChanged);
    }

    [Fact]
    public async Task A_first_install_with_nothing_on_disk_raises_no_prior_version_anomaly()
    {
        SeedInstalledWithNoInstance(PluginTypeId);

        var act = async () => await InstallAsync();

        await act.Should().NotThrowAsync();
    }
}
