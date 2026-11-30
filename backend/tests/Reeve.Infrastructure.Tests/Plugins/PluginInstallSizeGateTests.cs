using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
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
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Plugins.Testing;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallSizeGateTests : IDisposable
{
    private const string PluginTypeId = "zigbee2mqtt";
    private const string NewVersion = "1.1.0";
    private const string OldVersion = "1.0.0";
    private const string DllAssetName = "Reeve.Plugins.Zigbee2Mqtt.dll";
    private const string LayerDigest = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";

    private const long StoreCapBytes = 7L * 1024 * 1024;

    private const long ClientOwnCapBytes = 256L * 1024 * 1024;

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager instanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly INativePluginTypeRegistrar nativeTypeRegistrar = Substitute.For<INativePluginTypeRegistrar>();
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly IOciArtifactClient ociClient = Substitute.For<IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly string pluginsRoot;

    public PluginInstallSizeGateTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);

        pluginsRoot = Path.Combine(Path.GetTempPath(), "reeve-install-size-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pluginsRoot);

        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { PermissionCodes.IntegrationsManage }));

        nativeTypeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(true, PluginTypeId, null));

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

    private static string ManifestJson() => $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{NewVersion}}",
      "displayName": "Zigbee2MQTT",
      "dllAssetName": "{{DllAssetName}}",
      "sha256": "{{PluginFixtureEntry.Sha256}}"
    }
    """;

    private void SeedRunningInstanceAwaitingUpdate()
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-common-plugins/{PluginTypeId}", "Zigbee2MQTT", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, NewVersion, DateTimeOffset.UnixEpoch, ManifestJson(),
            $"{OciHost}/reeve-common-plugins/{PluginTypeId}:{NewVersion}", LayerDigest,
            isYanked: false, DateTimeOffset.UnixEpoch));

        db.PluginInstances.Add(new PluginInstance(
            instanceId, PluginTypeId, "Zigbee2MQTT", isEnabled: true, DateTimeOffset.UnixEpoch));
        db.PluginGrants.Add(new PluginGrant(
            repoId, PluginTypeId, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
            DateTimeOffset.UnixEpoch, installedVersion: OldVersion));
        db.SaveChanges();

        instanceManager.IsInstanceRunning(instanceId).Returns(true);
    }

    private PluginRepositoryService CreateService(IPluginArtifactStore artifactStore)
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
            artifactStore,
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

    private InstallPluginFromRepositoryRequest UpdateRequest() =>
        new(NewVersion, "Zigbee2MQTT", AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId);

    [Fact]
    public async Task The_pull_is_capped_at_what_the_artifact_store_will_accept()
    {
        SeedRunningInstanceAwaitingUpdate();

        await CreateService(new TestPluginArtifactStore(StoreCapBytes))
            .InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        await ociClient.Received(1).PullBlobAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), StoreCapBytes, Arg.Any<CancellationToken>());

        await ociClient.DidNotReceive().PullBlobAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Is<long?>(cap => cap != StoreCapBytes), Arg.Any<CancellationToken>());
        StoreCapBytes.Should().NotBe(ClientOwnCapBytes);
    }

    [Fact]
    public async Task An_oversized_artifact_is_refused_as_a_size_problem_and_not_as_a_pull_failure()
    {
        SeedRunningInstanceAwaitingUpdate();
        const long declaredBytes = StoreCapBytes * 9;
        ociClient.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns<byte[]>(_ => throw new OciBlobTooLargeException(declaredBytes, StoreCapBytes));

        var act = async () => await CreateService(new TestPluginArtifactStore(StoreCapBytes))
            .InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        var failure = (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which;
        failure.Reason.Should().Be(PluginArtifactTooLargeException.ArtifactTooLargeReason);
        failure.Reason.Should().NotBe("oci_pull_failed");

        failure.Message.Should().Contain(declaredBytes.ToString()).And.Contain(StoreCapBytes.ToString());
    }

    [Fact]
    public void A_running_total_over_the_artifact_store_cap_is_refused_as_a_size_problem()
    {
        const long assetCap = 50L * 1024 * 1024;

        var refusal = PluginRepositoryService.RefuseOversizedAsset(StoreCapBytes + 1, assetCap, StoreCapBytes, LayerDigest);

        refusal.Should().BeOfType<PluginArtifactTooLargeException>();
        refusal!.Reason.Should().Be(PluginArtifactTooLargeException.ArtifactTooLargeReason);
        refusal.Message.Should().Contain(StoreCapBytes.ToString());
    }

    [Fact]
    public void The_lesser_asset_cap_still_refuses_under_its_own_reason()
    {
        const long assetCap = 1024;

        var refusal = PluginRepositoryService.RefuseOversizedAsset(assetCap + 1, assetCap, StoreCapBytes, LayerDigest);

        refusal.Should().NotBeNull();
        refusal!.Reason.Should().Be("asset_too_large");
        refusal.Message.Should().Contain(assetCap.ToString());
    }

    [Fact]
    public void Equal_caps_keep_the_reason_the_asset_cap_reported_before_and_a_fitting_asset_passes()
    {
        const long cap = 4096;

        PluginRepositoryService.RefuseOversizedAsset(cap + 1, cap, cap, LayerDigest)!
            .Reason.Should().Be("asset_too_large");
        PluginRepositoryService.RefuseOversizedAsset(cap, cap, cap, LayerDigest).Should().BeNull();
        PluginRepositoryService.RefuseOversizedAsset(cap, cap, StoreCapBytes, LayerDigest).Should().BeNull();
    }

    [Fact]
    public async Task A_pull_that_failed_for_another_reason_is_still_reported_as_a_pull_failure()
    {
        SeedRunningInstanceAwaitingUpdate();
        ociClient.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns<byte[]>(_ => throw new OciPullException("Failed to fetch OCI blob (503)."));

        var act = async () => await CreateService(new TestPluginArtifactStore(StoreCapBytes))
            .InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        var failure = (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which;
        failure.Reason.Should().Be("oci_pull_failed");
    }
}
