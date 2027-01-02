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
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Xunit;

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
      "declared": {{PluginFixtureEntry.DeclaredSection}},
      "minSdkVersion": "1.0.0",
      "sha256": "{{Sha256}}",
      "permissions": ["devices.read", "http.outbound"],
      "hosts": [{{(version == CandidateVersion ? "\"api.example.com\", \"cloud.example.com\"" : "\"api.example.com\"")}}]
    }
    """;

    private Task RunSweepAsync()
        => CreateService().ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);

    private PluginOperation OpenOperation(bool isSubscriptionAttempt)
    {
        var operation = new PluginOperation(
            PluginOperationKind.Update, PluginTypeId, repoId, InstalledVersion, CandidateVersion, actorId, "replica-1",
            DateTimeOffset.UnixEpoch, isSubscriptionAttempt);
        db.PluginOperations.Add(operation);
        db.SaveChanges();
        return operation;
    }

    private void RolloutProgressedAt(DateTimeOffset at)
    {
        updates.ForTypeAsync(PluginTypeId, Arg.Any<CancellationToken>())
            .Returns(new ActivePluginUpdate(Guid.NewGuid(), CandidateVersion, at));
        updates.PhaseBudget.Returns(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task A_type_with_an_open_operation_is_left_to_the_upkeep()
    {
        OpenOperation(isSubscriptionAttempt: true);
        RolloutProgressedAt(DateTimeOffset.UnixEpoch);

        await RunSweepAsync();

        sub.PendingApprovalVersion.Should().BeNull();
        sub.AutoUpdateAttempts.Should().Be(0);
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
        await oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task An_attempt_that_makes_no_progress_is_reported_as_stalled()
    {
        OpenOperation(isSubscriptionAttempt: true);
        RolloutProgressedAt(DateTimeOffset.UnixEpoch.AddHours(-1));

        await RunSweepAsync();

        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.autoupdate.applied" && AuditMetadataReader.Reason(e) == "update_stalled"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_candidate_parked_after_its_attempts_are_spent_is_not_reached_again()
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            sub.CountAttempt(CandidateVersion);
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
            sub.CountAttempt(CandidateVersion);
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
            db,
            NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            audit,
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            pluginsOptions,
            new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            oci,
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IPluginTypeView>(),
            Reeve.Tests.Shared.TestPluginRegistry.Of(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            activeUpdates: updates,
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            operations: new Reeve.Tests.Shared.StoredPluginOperations(db),
            poolCheck: Reeve.Tests.Shared.TestPoolChecks.Accepting,
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), workloadWrites: new Reeve.Infrastructure.Tests.Workloads.Consent.UntransactedWorkloadWrites(), reconcileNudge: NSubstitute.Substitute.For<Reeve.Workloads.Abstractions.IWorkloadReconcileNudge>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }
}
