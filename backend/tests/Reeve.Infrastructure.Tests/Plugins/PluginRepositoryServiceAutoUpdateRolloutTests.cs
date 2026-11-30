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
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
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

public sealed class PluginRepositoryServiceAutoUpdateRolloutTests : IDisposable
{
    private const string PluginTypeId = "my-plugin";
    private const string InstalledVersion = "3.8.0";
    private const string CandidateVersion = "3.9.0";
    private const string Sha256 = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IActivePluginUpdates updates = Substitute.For<IActivePluginUpdates>();
    private readonly Reeve.Application.Repositories.IOciArtifactClient oci =
        Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly PluginAutoUpdateSubscription sub;

    public PluginRepositoryServiceAutoUpdateRolloutTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"autoupdate-rollout-{Guid.NewGuid()}")
            .Options);
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-plugin-{PluginTypeId}", "My Plugin", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        foreach (var version in new[] { InstalledVersion, CandidateVersion })
        {
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoId, version, DateTimeOffset.UnixEpoch, ManifestFor(version),
                $"{OciHost}/reeve-plugin-{PluginTypeId}:{version}", Sha256, isYanked: false, DateTimeOffset.UnixEpoch));
        }

        db.PluginGrants.Add(new PluginGrant(
            repoId, PluginTypeId, ["devices.read"], [], [], DateTimeOffset.UnixEpoch, installedVersion: InstalledVersion));
        db.PluginInstallations.Add(new PluginInstallation(
            repoId, PluginTypeId, InstalledVersion, actorId, DateTimeOffset.UnixEpoch));
        sub = new PluginAutoUpdateSubscription(
            Guid.NewGuid(), PluginTypeId, repoId, InstalledVersion,
            PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch);
        db.PluginAutoUpdateSubscriptions.Add(sub);
        db.SaveChanges();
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

    private Task RunSweepAsync()
        => CreateService().ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);

    private void AwaitRollout(PluginUpdateOutcomeState state, string? detail = null)
    {
        sub.BeginAttempt(CandidateVersion, DateTimeOffset.UnixEpoch);
        updates.RolloutOutcomeAsync(PluginTypeId, CandidateVersion, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new PluginUpdateOutcome(state, InstalledVersion, CandidateVersion, detail));
        db.SaveChanges();
    }

    [Fact]
    public async Task A_rollout_still_running_holds_the_subscription_back_without_judging_the_candidate()
    {
        AwaitRollout(PluginUpdateOutcomeState.InProgress);

        await RunSweepAsync();

        sub.PendingApprovalVersion.Should().BeNull();
        sub.AutoUpdateAttemptStartedUtc.Should().NotBeNull();
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task After_a_rollback_the_candidate_is_offered_again_on_the_next_pass()
    {
        AwaitRollout(PluginUpdateOutcomeState.RolledBack, "SpecHashMismatch");

        await RunSweepAsync();

        sub.BaselineVersion.Should().Be(InstalledVersion);
        sub.PendingApprovalVersion.Should().BeNull("the rollback pass only settles; the retry waits for the next one");
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.autoupdate.applied"
                && AuditMetadataReader.Reason(e) == "update_rolled_back"),
            Arg.Any<CancellationToken>());

        await RunSweepAsync();

        sub.PendingApprovalVersion.Should().Be(CandidateVersion, "the second pass reaches the candidate again");
    }

    [Fact]
    public async Task A_candidate_parked_after_its_attempts_are_spent_is_not_reached_again()
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            sub.BeginAttempt(CandidateVersion, DateTimeOffset.UnixEpoch);
            sub.EndAttempt();
        }

        sub.SetPendingApproval(CandidateVersion, "[]", DateTimeOffset.UnixEpoch);
        db.SaveChanges();

        await RunSweepAsync();
        await RunSweepAsync();

        sub.PendingApprovalDetectedUtc.Should().Be(DateTimeOffset.UnixEpoch, "the park was left exactly as the operator sees it");
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
        await oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_candidate_whose_park_was_retired_by_a_mode_change_is_parked_again_and_announced()
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            sub.BeginAttempt(CandidateVersion, DateTimeOffset.UnixEpoch);
            sub.EndAttempt();
        }

        sub.SetPendingApproval(CandidateVersion, "[]", DateTimeOffset.UnixEpoch);
        sub.SetMode(PluginAutoUpdateMode.FollowLatestPatch);
        db.SaveChanges();
        await RunSweepAsync();
        sub.PendingApprovalVersion.Should().BeNull("precondition: the narrower line no longer offers the parked version");

        sub.SetMode(PluginAutoUpdateMode.FollowLatestMinor);
        db.SaveChanges();
        audit.ClearReceivedCalls();
        await RunSweepAsync();
        await RunSweepAsync();

        sub.PendingApprovalVersion.Should().Be(CandidateVersion);
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.autoupdate.blocked" && AuditMetadataReader.Reason(e) == "update_rolled_back"),
            Arg.Any<CancellationToken>());
        await oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_rollout_that_committed_is_audited_as_applied_from_the_version_it_replaced()
    {
        AwaitRollout(PluginUpdateOutcomeState.Completed);
        sub.FollowInstall(CandidateVersion, CandidateVersion);
        db.SaveChanges();

        await RunSweepAsync();

        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.autoupdate.applied"
                && AuditMetadataReader.Field(e, "success") == "True"
                && AuditMetadataReader.Field(e, "oldVersion") == InstalledVersion
                && AuditMetadataReader.Field(e, "newVersion") == CandidateVersion),
            Arg.Any<CancellationToken>());
        sub.AutoUpdateAttemptStartedUtc.Should().BeNull();
    }

    [Fact]
    public async Task A_subscription_whose_rollout_cannot_be_read_does_not_stop_the_pass_for_the_others()
    {
        sub.BeginAttempt(CandidateVersion, DateTimeOffset.UnixEpoch);
        updates.RolloutOutcomeAsync(PluginTypeId, CandidateVersion, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns<Task<PluginUpdateOutcome?>>(_ => throw new InvalidOperationException("outcome store unavailable"));

        var other = new PluginAutoUpdateSubscription(
            Guid.NewGuid(), "other-plugin", repoId, InstalledVersion, PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch);
        other.BeginAttempt(CandidateVersion, DateTimeOffset.UnixEpoch);
        updates.RolloutOutcomeAsync("other-plugin", CandidateVersion, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new PluginUpdateOutcome(PluginUpdateOutcomeState.RolledBack, InstalledVersion, CandidateVersion, "SpecHashMismatch"));
        db.PluginAutoUpdateSubscriptions.Add(other);
        db.SaveChanges();

        await RunSweepAsync();

        other.AutoUpdateAttemptStartedUtc.Should().BeNull("its rollback was settled although the first subscription faulted");
        sub.AutoUpdateAttemptStartedUtc.Should().NotBeNull("the unreadable rollout is read again next pass");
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
            activeUpdates: updates,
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
