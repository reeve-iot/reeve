using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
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
using Reeve.Application.Plugins.Validation;
using Reeve.Application.Versioning;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Versioning;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceHostVersionGateTests : IDisposable
{
    private const string PluginTypeId = "zigbee2mqtt";
    private const string NewVersion = "1.1.0";
    private const string OldVersion = "1.0.0";
    private const string DllAssetName = "Reeve.Plugins.Zigbee2Mqtt.dll";
    private const string LayerDigest = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";

    private const string HostVersion = "2.37.1";
    private const string FloorAboveHost = "2.39.0";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager instanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly INativePluginTypeRegistrar nativeTypeRegistrar = Substitute.For<INativePluginTypeRegistrar>();
    private readonly IWasmHotInstaller hotInstaller = Substitute.For<IWasmHotInstaller>();
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly Reeve.Application.Repositories.IOciArtifactClient ociClient =
        Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly string pluginsRoot;

    public PluginRepositoryServiceHostVersionGateTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);

        pluginsRoot = Path.Combine(Path.GetTempPath(), "reeve-hostversion-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pluginsRoot);

        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { PermissionCodes.IntegrationsManage }));

        nativeTypeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(true, PluginTypeId, null)
            {
                Result = new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(NewVersion),
            });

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

    private static string ManifestJson(string? minBackendVersion) => $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{NewVersion}}",
      "displayName": "Zigbee2MQTT",
      "dllAssetName": "{{DllAssetName}}",
      "sha256": "{{PluginFixtureEntry.Sha256}}"{{(minBackendVersion is null ? "" : $",\n      \"minBackendVersion\": \"{minBackendVersion}\"")}}
    }
    """;

    private void SeedRunningInstanceAwaitingUpdate(string? minBackendVersion)
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-common-plugins/{PluginTypeId}", "Zigbee2MQTT", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, NewVersion, DateTimeOffset.UnixEpoch, ManifestJson(minBackendVersion),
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

    private sealed class FakeAppVersion(SemVer version) : IAppVersionProvider
    {
        public string InformationalVersion => version.ToString();
        public SemVer Version => version;
    }

    private PluginRepositoryService CreateService(CompatibilityEnforcementMode mode)
    {
        SemVer.TryParse(HostVersion, out var host);
        var enforcer = new CompatibilityEnforcer(
            new FakeAppVersion(host),
            Options.Create(new CompatibilityOptions { CompatibilityEnforcement = mode }));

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
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            hotInstaller,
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
            enforcer,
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
            hostRuntime: new HostRuntimeVersion(Environment.Version.Major, host, WarnOnFloor: mode == CompatibilityEnforcementMode.Warn),
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private InstallPluginFromRepositoryRequest UpdateRequest() =>
        new(NewVersion, "Zigbee2MQTT", AcknowledgedAnomalies: new[] { "unsigned_install" }, InstanceId: instanceId);

    [Fact]
    public async Task Enforce_refuses_a_release_whose_floor_is_above_this_host()
    {
        SeedRunningInstanceAwaitingUpdate(FloorAboveHost);

        var act = async () => await CreateService(CompatibilityEnforcementMode.Enforce)
            .InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        var failure = (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which;
        failure.Reason.Should().Be("incompatible_host_version");
        failure.Message.Should().Contain(FloorAboveHost).And.Contain(HostVersion);
    }

    [Fact]
    public async Task A_refused_install_never_fetches_the_artifact_and_leaves_the_pin_where_it_was()
    {
        SeedRunningInstanceAwaitingUpdate(FloorAboveHost);

        var act = async () => await CreateService(CompatibilityEnforcementMode.Enforce)
            .InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);
        await act.Should().ThrowAsync<PluginInstallFailedException>();

        await ociClient.DidNotReceive().PullBlobAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>());

        var grant = await db.PluginGrants.AsNoTracking().SingleAsync();
        grant.InstalledVersion.Should().Be(OldVersion);
        await instanceManager.DidNotReceive().ReloadPluginInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Warn_installs_the_very_release_Enforce_refuses()
    {
        SeedRunningInstanceAwaitingUpdate(FloorAboveHost);

        var act = async () => await CreateService(CompatibilityEnforcementMode.Warn)
            .InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        await act.Should().NotThrowAsync();
        var grant = await db.PluginGrants.AsNoTracking().SingleAsync();
        grant.InstalledVersion.Should().Be(NewVersion);
        await hotInstaller.Received(1).MigrateSensitiveConfigurationBestEffortAsync(
            PluginTypeId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Warn_reports_a_reload_the_floor_refused_as_a_backend_upgrade_not_a_restart()
    {
        SeedRunningInstanceAwaitingUpdate(FloorAboveHost);
        instanceManager.ReloadPluginInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Failed(
                $"{PreflightValidationFailure.Codes.MinBackendVersionFail}: Manifest requires backend >= {FloorAboveHost}; running host is {HostVersion}.",
                "2.0.0"));

        var response = await CreateService(CompatibilityEnforcementMode.Warn)
            .InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        response.RequiresRestart.Should().BeFalse("a restart re-runs the same comparison and refuses again");
        response.HostUpgradeReason.Should().NotBeNull()
            .And.Subject.As<string>().Should().Contain(FloorAboveHost).And.Contain(HostVersion);
    }

    [Fact]
    public async Task A_floor_this_host_satisfies_installs_under_Enforce()
    {
        SeedRunningInstanceAwaitingUpdate("2.30.0");

        var act = async () => await CreateService(CompatibilityEnforcementMode.Enforce)
            .InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_manifest_declaring_no_floor_installs_under_Enforce()
    {
        SeedRunningInstanceAwaitingUpdate(minBackendVersion: null);

        var act = async () => await CreateService(CompatibilityEnforcementMode.Enforce)
            .InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task The_refusal_is_audited_with_its_own_reason()
    {
        SeedRunningInstanceAwaitingUpdate(FloorAboveHost);

        var act = async () => await CreateService(CompatibilityEnforcementMode.Enforce)
            .InstallAsync(actorId, repoId, UpdateRequest(), CancellationToken.None);
        await act.Should().ThrowAsync<PluginInstallFailedException>();

        await auditWriter.Received().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.install.failed"
                && AuditMetadataReader.Reason(e) == "incompatible_host_version"),
            Arg.Any<CancellationToken>());
        await auditWriter.Received().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.install.failed"
                && (AuditMetadataReader.Field(e, "detail") ?? "").Contains(FloorAboveHost)
                && (AuditMetadataReader.Field(e, "detail") ?? "").Contains(HostVersion)),
            Arg.Any<CancellationToken>());
        await auditWriter.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.install.succeeded"), Arg.Any<CancellationToken>());
    }

    private PluginAutoUpdateSubscription SubscribeToMinorUpdates()
    {
        var sub = new PluginAutoUpdateSubscription(
            Guid.NewGuid(), PluginTypeId, repoId, OldVersion, PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch);
        db.PluginAutoUpdateSubscriptions.Add(sub);
        db.SaveChanges();
        return sub;
    }

    [Theory]
    [InlineData(CompatibilityEnforcementMode.Enforce)]
    [InlineData(CompatibilityEnforcementMode.Warn)]
    public async Task Auto_update_holds_a_release_whose_floor_is_above_this_host_and_installs_nothing(CompatibilityEnforcementMode mode)
    {
        SeedRunningInstanceAwaitingUpdate(FloorAboveHost);
        var sub = SubscribeToMinorUpdates();

        await CreateService(mode).ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);

        var held = await db.PluginAutoUpdateSubscriptions.AsNoTracking().SingleAsync(s => s.Id == sub.Id);
        held.PendingApprovalVersion.Should().Be(NewVersion);
        held.PendingApprovalAnomaliesJson.Should().Contain("incompatible_host_version");
        (await db.PluginGrants.AsNoTracking().SingleAsync()).InstalledVersion.Should().Be(OldVersion);
        await ociClient.DidNotReceive().PullBlobAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>());
        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.autoupdate.blocked"
                && AuditMetadataReader.Reason(e) == "incompatible_host_version"
                && (AuditMetadataReader.Field(e, "detail") ?? "").Contains(FloorAboveHost)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_host_hold_is_kept_quietly_across_passes()
    {
        SeedRunningInstanceAwaitingUpdate(FloorAboveHost);
        SubscribeToMinorUpdates();
        var service = CreateService(CompatibilityEnforcementMode.Warn);

        await service.ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);
        await service.ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.autoupdate.blocked"), Arg.Any<CancellationToken>());
        await auditWriter.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.autoupdate.park_superseded"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_host_hold_is_released_once_the_host_satisfies_the_release()
    {
        SeedRunningInstanceAwaitingUpdate("2.30.0");
        var sub = SubscribeToMinorUpdates();
        sub.SetPendingApproval(NewVersion, AutoUpdateHostGate.HoldAnomaliesJson("incompatible_host_version"), DateTimeOffset.UnixEpoch);
        db.SaveChanges();

        await CreateService(CompatibilityEnforcementMode.Enforce).ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.autoupdate.park_superseded"), Arg.Any<CancellationToken>());
        var after = await db.PluginAutoUpdateSubscriptions.AsNoTracking().SingleAsync(s => s.Id == sub.Id);
        (after.PendingApprovalAnomaliesJson ?? "").Should().NotContain("incompatible_host_version");
    }
}
