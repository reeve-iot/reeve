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

public sealed class PluginRepositoryServiceAutoUpdateBaselineTests : IDisposable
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
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();

    public PluginRepositoryServiceAutoUpdateBaselineTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"autoupdate-baseline-{Guid.NewGuid()}")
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

    private void SeedRepositoryWithReleases()
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-plugin-{PluginTypeId}", "My Plugin", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));

        foreach (var version in new[] { StaleBaseline, InstalledVersion, CandidateVersion })
        {
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoId, version, DateTimeOffset.UnixEpoch, ManifestFor(version),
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
    public async Task A_candidate_above_the_INSTALL_is_reached_although_the_stored_baseline_is_a_major_behind()
    {
        SeedRepositoryWithReleases();
        SeedSubscription(StaleBaseline);
        SeedInstallation(InstalledVersion);

        var sub = await RunSweepAsync();

        sub.PendingApprovalVersion.Should().Be(CandidateVersion,
            "3.9.0 is the next minor above the INSTALLED 3.8.0, whatever the stored baseline still says");
    }

    private void SeedRelease(string version)
        => db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, version, DateTimeOffset.UnixEpoch, ManifestFor(version),
            $"{OciHost}/reeve-plugin-{PluginTypeId}:{version}", Sha256, isYanked: false, DateTimeOffset.UnixEpoch));

    [Fact]
    public async Task After_a_manual_install_of_a_new_major_the_stored_baseline_and_the_next_minor_are_right()
    {
        SeedRepositoryWithReleases();
        SeedRelease("4.0.0");
        SeedRelease("4.1.0");
        SeedSubscription(InstalledVersion);
        SeedInstallation(InstalledVersion);

        await PluginInstallationWriter.UpsertAsync(
            db, repoId, PluginTypeId, "4.0.0", actorId, DateTimeOffset.UnixEpoch.AddHours(1), CancellationToken.None);
        await db.SaveChangesAsync();
        db.PluginAutoUpdateSubscriptions.Single().BaselineVersion.Should().Be("4.0.0");

        var sub = await RunSweepAsync();

        sub.PendingApprovalVersion.Should().Be("4.1.0");
    }

    [Fact]
    public async Task A_rollback_out_of_a_line_stops_the_sweep_following_that_line()
    {
        SeedRepositoryWithReleases();
        SeedRelease("4.1.0");
        SeedRelease("4.2.0");
        SeedSubscription("4.1.0");
        SeedInstallation("4.1.0");

        await PluginInstallationWriter.UpsertAsync(
            db, repoId, PluginTypeId, InstalledVersion, actorId, DateTimeOffset.UnixEpoch.AddHours(1), CancellationToken.None);
        await db.SaveChangesAsync();

        var sub = await RunSweepAsync();

        sub.PendingApprovalVersion.Should().Be(CandidateVersion,
            "the operator runs 3.8.0 now, so 3.9.0 is the next minor and 4.2.0 is another line");
    }

    [Fact]
    public async Task With_no_installation_row_the_stale_baseline_still_reaches_nothing()
    {
        SeedRepositoryWithReleases();
        SeedSubscription(StaleBaseline);

        var sub = await RunSweepAsync();

        sub.PendingApprovalVersion.Should().BeNull(
            "FollowLatestMinor cannot cross a major, and 2.69.0 is the only baseline on offer");
    }

    [Fact]
    public async Task A_baseline_the_operator_pushed_ABOVE_the_install_is_not_undone_by_the_install()
    {
        SeedRepositoryWithReleases();
        SeedSubscription(CandidateVersion);
        SeedInstallation(InstalledVersion);

        var sub = await RunSweepAsync();

        sub.PendingApprovalVersion.Should().BeNull(
            "3.9.0 was rejected, so the baseline sits at 3.9.0 and no published release is above it");
    }

    [Fact]
    public async Task An_installation_row_for_ANOTHER_type_does_not_move_this_baseline()
    {
        SeedRepositoryWithReleases();
        SeedSubscription(StaleBaseline);
        db.PluginInstallations.Add(new PluginInstallation(
            repoId, "someone-else", InstalledVersion, actorId, DateTimeOffset.UnixEpoch));
        db.SaveChanges();

        var sub = await RunSweepAsync();

        sub.PendingApprovalVersion.Should().BeNull(
            "the only 3.x install on record belongs to a different plugin type");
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
}
