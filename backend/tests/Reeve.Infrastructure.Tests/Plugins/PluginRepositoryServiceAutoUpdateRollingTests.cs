using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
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

using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Core;
using Reeve.Workloads.EntityFrameworkCore;
using Reeve.Workloads.Testing;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.BackendCluster;
using NSubstitute.ExceptionExtensions;
namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceAutoUpdateRollingTests : IDisposable
{
    private const string PluginTypeId = "my-plugin";
    private const string InstalledVersion = "3.8.0";
    private const string RollingVersion = "3.8.5";
    private const string CandidateVersion = "3.9.0";
    private const string Sha256 = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";
    private static readonly DateTimeOffset Now = new(2026, 10, 2, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly Reeve.Application.Repositories.IOciArtifactClient oci =
        Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
    private readonly CapturingLogger<PluginRepositoryService> logger = new();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();
    private IBackendSilos silos = new FixedBackendSilos(1);

    public PluginRepositoryServiceAutoUpdateRollingTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"autoupdate-rolling-{Guid.NewGuid()}")
            .Options);
        SeedRepositoryWithSubscription();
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
      "permissions": ["devices.read"]
    }
    """;

    private void SeedRepositoryWithSubscription()
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-plugin-{PluginTypeId}", "My Plugin", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        foreach (var version in new[] { InstalledVersion, RollingVersion, CandidateVersion })
        {
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoId, version, DateTimeOffset.UnixEpoch, ManifestFor(version),
                $"{OciHost}/reeve-plugin-{PluginTypeId}:{version}", Sha256, isYanked: false, DateTimeOffset.UnixEpoch));
        }

        db.PluginGrants.Add(new PluginGrant(
            repoId, PluginTypeId, ["devices.read"], [], [], DateTimeOffset.UnixEpoch, installedVersion: InstalledVersion));
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
            Guid.NewGuid(), PluginTypeId, repoId, InstalledVersion,
            PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch));
        db.PluginInstallations.Add(new PluginInstallation(
            repoId, PluginTypeId, InstalledVersion, actorId, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private void SeedRollingUpdate(
        TimeSpan phaseAge, string moduleId = PluginTypeId, string toVersion = RollingVersion,
        Guid? cohort = null, int ordinal = 0, int size = 1)
    {
        var member = Guid.NewGuid();
        var workloads = db.Workloads();
        workloads.WorkloadInstances.Add(WorkloadInstance.Create(Guid.NewGuid(), member, moduleId, "controller", Now));
        var intent = cohort is { } id
            ? WorkloadUpdateIntent.Create(
                Guid.NewGuid(), member, InstalledVersion, toVersion, Now - TimeSpan.FromMinutes(30),
                new WorkloadUpdateCohortPlace(id, ordinal, size))
            : WorkloadUpdateIntent.Create(Guid.NewGuid(), member, InstalledVersion, toVersion, Now - phaseAge);
        typeof(WorkloadUpdateIntent).GetProperty(nameof(WorkloadUpdateIntent.PhaseEnteredAtUtc))!
            .SetValue(intent, Now - phaseAge);
        workloads.WorkloadUpdateIntents.Add(intent);
        workloads.SaveChanges();
    }

    private void SeedCohort(params TimeSpan[] phaseAges)
    {
        var cohort = Guid.NewGuid();
        for (var ordinal = 0; ordinal < phaseAges.Length; ordinal++)
        {
            SeedRollingUpdate(phaseAges[ordinal], cohort: cohort, ordinal: ordinal, size: phaseAges.Length);
        }
    }

    private async Task<PluginAutoUpdateSubscription> RunSweepAsync()
    {
        await CreateService().ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);
        return db.PluginAutoUpdateSubscriptions.Single();
    }

    [Fact]
    public async Task An_update_that_is_progressing_is_waited_out_without_a_report()
    {
        SeedRollingUpdate(phaseAge: TimeSpan.FromMinutes(1));

        var sub = await RunSweepAsync();
        await RunSweepAsync();

        logger.Warnings.Should().BeEmpty();
        logger.Infos.Should().Contain(m => m.Contains("waiting for the update to " + RollingVersion));
        sub.PendingApprovalVersion.Should().BeNull("the candidate was not judged while the type is mid-update");
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
        await oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_backend_cluster_that_cannot_be_read_waits_without_judging_the_candidate_or_reporting_a_stall()
    {
        var unreadable = Substitute.For<IBackendSilos>();
        unreadable.CountActiveAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("not counted"));
        silos = unreadable;
        SeedRollingUpdate(phaseAge: TimeSpan.FromHours(3));

        var sub = await RunSweepAsync();

        logger.Warnings.Should().ContainSingle().Which.Should().Contain("skips its stall check");
        sub.PendingApprovalVersion.Should().BeNull();
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
        await oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task An_update_that_has_stalled_is_reported_on_every_pass()
    {
        SeedRollingUpdate(phaseAge: TimeSpan.FromHours(3));

        var sub = await RunSweepAsync();
        await RunSweepAsync();

        logger.Warnings.Should().HaveCount(2).And.OnlyContain(w => w.Contains(RollingVersion) && w.Contains(CandidateVersion));
        sub.PendingApprovalVersion.Should().BeNull();
        await audit.Received(2).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e =>
                e.Action == "plugin.autoupdate.applied" && AuditMetadataReader.Reason(e) == "update_stalled"),
            Arg.Any<CancellationToken>());
        await oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cohort_still_moving_is_not_reported_whatever_order_its_rows_come_in(bool newestFirst)
    {
        var ages = new[] { TimeSpan.FromMinutes(12), TimeSpan.FromMinutes(8), TimeSpan.FromMinutes(1) };
        SeedCohort(newestFirst ? ages.Reverse().ToArray() : ages);

        var sub = await RunSweepAsync();
        await RunSweepAsync();

        logger.Warnings.Should().BeEmpty();
        sub.PendingApprovalVersion.Should().BeNull();
        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task A_cohort_with_every_member_past_the_budget_is_reported()
    {
        SeedCohort(TimeSpan.FromHours(3), TimeSpan.FromHours(2), TimeSpan.FromHours(4));

        await RunSweepAsync();

        logger.Warnings.Should().ContainSingle().Which.Should().Contain(RollingVersion).And.Contain(CandidateVersion);
    }

    [Fact]
    public async Task A_candidate_that_is_the_rolling_target_is_not_waited_behind_itself()
    {
        SeedRollingUpdate(phaseAge: TimeSpan.FromMinutes(1), toVersion: CandidateVersion);

        var sub = await RunSweepAsync();

        sub.PendingApprovalVersion.Should().Be(CandidateVersion, "the pass went on to judge the candidate");
        logger.Infos.Should().NotContain(m => m.Contains("waiting for the update"));
        logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task An_update_of_another_type_does_not_hold_this_one_back()
    {
        SeedRollingUpdate(phaseAge: TimeSpan.FromMinutes(1), moduleId: "other-plugin");

        var sub = await RunSweepAsync();

        sub.PendingApprovalVersion.Should().Be(CandidateVersion);
        logger.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_with_no_update_running_reaches_the_candidate()
    {
        var sub = await RunSweepAsync();

        sub.PendingApprovalVersion.Should().Be(CandidateVersion);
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
        var workloads = db.Workloads();

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            audit,
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            new FixedClock(Now),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            oci,
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IPluginSensitiveConfigMigrationRunner>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            logger,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<IHostBuildConsensus>(),
            typeActivationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            activeUpdates: new ActivePluginUpdates(
                workloads, new WorkloadActiveIntentProvider(new WorkloadUpdateIntentRepository(workloads)), silos),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            operations: new Reeve.Tests.Shared.StoredPluginOperations(db),
            poolCheck: Reeve.Tests.Shared.TestPoolChecks.Accepting,
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<string> _warnings = [];
        private readonly List<string> _infos = [];

        public IReadOnlyList<string> Warnings => _warnings;

        public IReadOnlyList<string> Infos => _infos;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                _warnings.Add(formatter(state, exception));
            }
            else if (logLevel == LogLevel.Information)
            {
                _infos.Add(formatter(state, exception));
            }
        }
    }
}
