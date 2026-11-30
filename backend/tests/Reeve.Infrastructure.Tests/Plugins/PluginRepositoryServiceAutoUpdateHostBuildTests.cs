using System;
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
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceAutoUpdateHostBuildTests : IDisposable
{
    private const string PluginTypeId = "my-plugin";
    private const string StaleBaseline = "2.69.0";
    private const string InstalledVersion = "3.8.0";
    private const string CandidateVersion = "3.9.0";
    private const string Sha256 = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly Reeve.Application.Repositories.IOciArtifactClient oci =
        Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
    private readonly IHostBuildConsensus hostBuilds = Substitute.For<IHostBuildConsensus>();
    private readonly IPluginRollFleetGate rollFleet = Substitute.For<IPluginRollFleetGate>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();

    public PluginRepositoryServiceAutoUpdateHostBuildTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"autoupdate-host-builds-{Guid.NewGuid()}")
            .Options;
        db = new ReeveDbContext(options);
    }

    public void Dispose() => db.Dispose();

    private static string ManifestFor(string version) => $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{version}}",
      "displayName": "My Plugin",
      "dllAssetName": "MyPlugin.dll",
      "sha256": "{{Sha256}}",
      "permissions": ["devices.read"]
    }
    """;

    private const string DeploymentSection = """
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "controller",
            "displayName": "Controller",
            "image": { "ref": "registry.example.com/acme/zwave", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
            "kind": "service",
            "health": { "mode": "container" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      },
      """;

    private static string DeploymentManifestFor(string version) =>
        ManifestFor(version).Replace("\"permissions\"", DeploymentSection + "\n  \"permissions\"");

    private void SeedRepositoryWithReleases(bool deployment = false)
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-plugin-{PluginTypeId}", "My Plugin", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));

        foreach (var version in new[] { StaleBaseline, InstalledVersion, CandidateVersion })
        {
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoId, version, DateTimeOffset.UnixEpoch, deployment ? DeploymentManifestFor(version) : ManifestFor(version),
                $"{OciHost}/reeve-plugin-{PluginTypeId}:{version}", Sha256, isYanked: false,
                DateTimeOffset.UnixEpoch));
        }

        db.SaveChanges();
    }

    private void SeedSubscription(string baselineVersion)
    {
        db.PluginGrants.Add(new PluginGrant(
            repoId, PluginTypeId, ["devices.read"], [], [], DateTimeOffset.UnixEpoch,
            installedVersion: InstalledVersion));
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
            Guid.NewGuid(), PluginTypeId, repoId, baselineVersion,
            PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private void SeedInstallation(string installedVersion)
    {
        db.PluginInstallations.Add(new PluginInstallation(
            repoId, PluginTypeId, installedVersion, actorId, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private async Task<PluginAutoUpdateSubscription> RunSweepAsync()
    {
        await Record.ExceptionAsync(
            () => CreateService().ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None));
        return db.PluginAutoUpdateSubscriptions.Single();
    }

    [Fact]
    public async Task A_split_fleet_skips_the_candidate_with_no_park_and_no_audit()
    {
        SeedRepositoryWithReleases();
        SeedSubscription(InstalledVersion);
        SeedInstallation(InstalledVersion);
        hostBuilds.FindSplitAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<HostBuildSplit?>(new HostBuildSplit("split")));

        var sub = await RunSweepAsync();

        sub.PendingApprovalVersion.Should().BeNull("a park would ask the operator to approve an install the gate refuses");
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
        await oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_consensus_read_fault_skips_the_candidate_as_a_split_does()
    {
        SeedRepositoryWithReleases();
        SeedSubscription(InstalledVersion);
        SeedInstallation(InstalledVersion);
        hostBuilds.FindSplitAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<HostBuildSplit?>(new HostBuildSplit("unread", IsReadFault: true)));

        var sub = await RunSweepAsync();

        sub.PendingApprovalVersion.Should().BeNull();
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
        await oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_uniform_fleet_reaches_the_candidate()
    {
        SeedRepositoryWithReleases();
        SeedSubscription(InstalledVersion);
        SeedInstallation(InstalledVersion);
        hostBuilds.FindSplitAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<HostBuildSplit?>(null));

        var sub = await RunSweepAsync();

        sub.PendingApprovalVersion.Should().Be(CandidateVersion);
        await hostBuilds.Received(1).FindSplitAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_pass_reads_the_fleet_once_for_all_its_candidates()
    {
        SeedRepositoryWithReleases();
        SeedSubscription(InstalledVersion);
        SeedInstallation(InstalledVersion);
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
            Guid.NewGuid(), "second-plugin", repoId, InstalledVersion,
            PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
        hostBuilds.FindSplitAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<HostBuildSplit?>(new HostBuildSplit("split")));

        await Record.ExceptionAsync(
            () => CreateService().ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None));

        await hostBuilds.Received(1).FindSplitAsync(Arg.Any<CancellationToken>());
    }

    private void RefuseFleetSize() =>
        rollFleet.TryRefuse(out Arg.Any<string?>()).Returns(x => { x[0] = "FleetSize is required."; return true; });

    [Fact]
    public async Task An_unset_fleet_size_skips_a_deployment_update_with_no_park_and_no_audit_on_every_pass()
    {
        SeedRepositoryWithReleases(deployment: true);
        SeedSubscription(InstalledVersion);
        SeedInstallation(InstalledVersion);
        RefuseFleetSize();

        await RunSweepAsync();
        var sub = await RunSweepAsync();

        sub.PendingApprovalVersion.Should().BeNull();
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
        await oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task An_unset_fleet_size_does_not_hold_back_an_update_that_deploys_nothing()
    {
        SeedRepositoryWithReleases();
        SeedSubscription(InstalledVersion);
        SeedInstallation(InstalledVersion);
        RefuseFleetSize();

        var sub = await RunSweepAsync();

        sub.PendingApprovalVersion.Should().Be(CandidateVersion);
    }

    [Fact]
    public async Task A_pass_with_no_candidate_does_not_read_the_fleet()
    {
        SeedRepositoryWithReleases();
        SeedSubscription(CandidateVersion);
        SeedInstallation(CandidateVersion);

        await RunSweepAsync();

        await hostBuilds.DidNotReceiveWithAnyArgs().FindSplitAsync(default);
    }

    private PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions());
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
            audit,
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
            oci,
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
            hostBuilds: hostBuilds,
            rollFleet: rollFleet,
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
}
