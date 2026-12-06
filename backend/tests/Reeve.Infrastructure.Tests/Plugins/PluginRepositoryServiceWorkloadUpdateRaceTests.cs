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
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Update;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceWorkloadUpdateRaceTests : IDisposable
{
    private const string PluginTypeId = "acme.matter";
    private const string Installed = "4.0.0";
    private const string Candidate = "4.1.0";
    private static readonly DateTimeOffset At = new(2026, 10, 1, 8, 45, 0, TimeSpan.Zero);

    private readonly DbContextOptions<ReeveDbContext> dbOptions =
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private readonly ReeveDbContext db;
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IWorkloadUpdateInitiator initiator = Substitute.For<IWorkloadUpdateInitiator>();
    private readonly IWorkloadInstanceRepository rows = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IActivePluginUpdates activeUpdates = Substitute.For<IActivePluginUpdates>();
    private readonly IClusterMutexProvider locks = Substitute.For<IClusterMutexProvider>();
    private readonly Guid repositoryId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();

    public PluginRepositoryServiceWorkloadUpdateRaceTests()
    {
        db = new ReeveDbContext(dbOptions);
        db.PluginInstances.Add(new PluginInstance(instanceId, PluginTypeId, "Matter", isEnabled: true, At));
        db.PluginInstallations.Add(new PluginInstallation(repositoryId, PluginTypeId, Installed, Guid.NewGuid(), At));
        db.SaveChanges();
        db.ChangeTracker.Clear();

        initiator.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(WorkloadUpdateInitiationResult.Started(Guid.NewGuid())));
        locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IClusterMutex?>(Substitute.For<IClusterMutex>()));
        rows.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                [WorkloadInstance.Create(Guid.NewGuid(), instanceId, PluginTypeId, "agent", At)]));
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task An_update_to_a_version_a_peer_committed_after_the_baseline_was_read_stages_no_second_intent()
    {
        PeerCommitsWhileThisInstallWaitsForTheLock();

        var staging = await InitiateAsync();

        staging.Answer.Should().Be(PluginRepositoryService.UpdateStagingAnswer.AlreadyInstalled);
        await initiator.DidNotReceiveWithAnyArgs().InitiateAsync(default!, default);
    }

    [Fact]
    public async Task An_update_whose_start_lock_was_lost_stages_nothing_and_asks_for_a_retry()
    {
        var lost = Substitute.For<IClusterMutex>();
        lost.Lost.Returns(new CancellationToken(true));
        locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IClusterMutex?>(lost));

        var act = () => InitiateAsync();

        (await act.Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be(PluginInstallFailedException.InstallInProgressReason, "a retry on a serving replica starts it");
        await initiator.DidNotReceiveWithAnyArgs().InitiateAsync(default!, default);
        await lost.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task A_peer_commit_with_the_update_still_running_is_answered_by_the_initiator_so_parameters_are_compared()
    {
        PeerCommitsWhileThisInstallWaitsForTheLock();
        var running = Guid.NewGuid();
        activeUpdates.ForInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(running);
        activeUpdates.TargetVersionAsync(running, Arg.Any<CancellationToken>()).Returns(Candidate);
        initiator.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(WorkloadUpdateInitiationResult.AlreadyInProgress(running, submittedParametersDiffer: true)));

        var staging = await InitiateAsync(new Dictionary<string, string?> { ["port"] = "5541" });

        staging.Answer.Should().Be(PluginRepositoryService.UpdateStagingAnswer.Initiated);
        staging.Initiation!.SubmittedParametersDiffer.Should().BeTrue();
    }

    [Fact]
    public async Task A_peer_commit_that_has_finished_does_not_swallow_parameters_the_operator_sent()
    {
        PeerCommitsWhileThisInstallWaitsForTheLock();

        var staging = await InitiateAsync(new Dictionary<string, string?> { ["port"] = "5541" });

        staging.Answer.Should().Be(PluginRepositoryService.UpdateStagingAnswer.InstalledButParametersNotApplied);
        await initiator.DidNotReceiveWithAnyArgs().InitiateAsync(default!, default);
    }

    [Fact]
    public async Task A_peer_commit_that_has_finished_does_not_swallow_adopted_resources_either()
    {
        PeerCommitsWhileThisInstallWaitsForTheLock();

        var staging = await InitiateAsync(adopted: ["data"]);

        staging.Answer.Should().Be(PluginRepositoryService.UpdateStagingAnswer.InstalledButParametersNotApplied);
    }

    [Fact]
    public async Task A_running_update_to_another_version_is_refused_instead_of_reported_as_this_one()
    {
        var running = Guid.NewGuid();
        activeUpdates.TargetVersionAsync(running, Arg.Any<CancellationToken>()).Returns("4.2.0");
        initiator.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(WorkloadUpdateInitiationResult.AlreadyInProgress(running, submittedParametersDiffer: false)));

        var staging = await InitiateAsync();

        staging.Answer.Should().Be(PluginRepositoryService.UpdateStagingAnswer.RunningUpdateTargetsOtherVersion);
        staging.RunningTarget.Should().Be("4.2.0");
    }

    [Fact]
    public async Task A_running_update_to_the_requested_version_is_joined()
    {
        var running = Guid.NewGuid();
        activeUpdates.TargetVersionAsync(running, Arg.Any<CancellationToken>()).Returns(Candidate);
        initiator.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(WorkloadUpdateInitiationResult.AlreadyInProgress(running, submittedParametersDiffer: false)));

        var staging = await InitiateAsync();

        staging.Answer.Should().Be(PluginRepositoryService.UpdateStagingAnswer.Initiated);
        staging.Initiation!.IntentId.Should().Be(running);
    }

    [Fact]
    public async Task An_update_to_a_version_that_is_not_installed_stages_its_intent()
    {
        var staging = await InitiateAsync();

        staging.Answer.Should().Be(PluginRepositoryService.UpdateStagingAnswer.Initiated);
        staging.Initiation!.Outcome.Should().Be(WorkloadUpdateInitiationOutcome.Started);
        await initiator.Received(1).InitiateAsync(
            Arg.Is<WorkloadUpdateInitiationRequest>(r => r.PluginInstanceId == instanceId && r.CandidateVersion == Candidate),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_record_of_another_type_at_the_version_says_nothing_about_this_one()
    {
        db.PluginInstallations.Add(new PluginInstallation(repositoryId, "acme.other", Candidate, Guid.NewGuid(), At));
        await db.SaveChangesAsync();

        var staging = await InitiateAsync();

        staging.Answer.Should().Be(PluginRepositoryService.UpdateStagingAnswer.Initiated);
    }

    [Fact]
    public async Task A_record_at_the_version_from_another_repository_is_not_this_repositorys_install()
    {
        var otherRepository = Guid.NewGuid();
        var other = await db.PluginInstallations.SingleAsync(i => i.PluginTypeId == PluginTypeId);
        db.PluginInstallations.Remove(other);
        db.PluginInstallations.Add(new PluginInstallation(otherRepository, PluginTypeId, Candidate, Guid.NewGuid(), At));
        await db.SaveChangesAsync();

        var staging = await InitiateAsync();

        staging.Answer.Should().Be(PluginRepositoryService.UpdateStagingAnswer.Initiated);
        await initiator.Received(1).InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Parameters_the_workloads_already_hold_are_not_an_edit_after_the_version_landed()
    {
        PeerCommitsWhileThisInstallWaitsForTheLock();
        HoldParameters(new Dictionary<string, string> { ["port"] = "5540", ["token"] = "s3cret", ["unrelated"] = "x" });

        var staging = await InitiateAsync(new Dictionary<string, string?> { ["port"] = "5540", ["token"] = "***" });

        staging.Answer.Should().Be(PluginRepositoryService.UpdateStagingAnswer.AlreadyInstalled);
    }

    [Fact]
    public async Task A_changed_parameter_after_the_version_landed_is_not_swallowed()
    {
        PeerCommitsWhileThisInstallWaitsForTheLock();
        HoldParameters(new Dictionary<string, string> { ["port"] = "5540" });

        var staging = await InitiateAsync(new Dictionary<string, string?> { ["port"] = "5541" });

        staging.Answer.Should().Be(PluginRepositoryService.UpdateStagingAnswer.InstalledButParametersNotApplied);
    }

    [Fact]
    public async Task A_parameter_no_workload_holds_is_not_swallowed()
    {
        PeerCommitsWhileThisInstallWaitsForTheLock();
        HoldParameters(new Dictionary<string, string> { ["port"] = "5540" });

        var staging = await InitiateAsync(new Dictionary<string, string?> { ["port"] = "5540", ["existingClaim.data"] = "pvc-1" });

        staging.Answer.Should().Be(PluginRepositoryService.UpdateStagingAnswer.InstalledButParametersNotApplied);
    }

    [Fact]
    public async Task A_running_update_to_another_version_surfaces_as_the_refusal_the_api_maps_to_409()
    {
        var staging = new PluginRepositoryService.UpdateStaging(
            PluginRepositoryService.UpdateStagingAnswer.RunningUpdateTargetsOtherVersion, RunningTarget: "4.2.0");

        var refusal = PluginRepositoryService.RefusalFor(staging, PluginTypeId, Candidate);

        refusal!.Reason.Should().Be(PluginInstallFailedException.InstallInProgressReason);
        refusal.Message.Should().Contain("4.2.0");
    }

    [Fact]
    public void A_running_update_refusal_says_what_to_do_when_the_roll_is_halted_and_not_that_a_halted_roll_finishes()
    {
        var staging = new PluginRepositoryService.UpdateStaging(
            PluginRepositoryService.UpdateStagingAnswer.RunningUpdateTargetsOtherVersion, RunningTarget: "4.2.0");

        var message = PluginRepositoryService.RefusalFor(staging, PluginTypeId, Candidate)!.Message;

        message.Should().Contain("once it finishes").And.Contain("halted").And.Contain("retried or given up first")
            .And.EndWith("and the update has to end after that.");
    }

    [Fact]
    public void An_answer_that_installs_or_joins_is_not_a_refusal()
    {
        foreach (var answer in new[] { PluginRepositoryService.UpdateStagingAnswer.Initiated, PluginRepositoryService.UpdateStagingAnswer.AlreadyInstalled })
        {
            PluginRepositoryService.RefusalFor(new PluginRepositoryService.UpdateStaging(answer), PluginTypeId, Candidate).Should().BeNull();
        }
    }

    private void HoldParameters(IReadOnlyDictionary<string, string> values)
    {
        var row = WorkloadInstance.Create(Guid.NewGuid(), instanceId, PluginTypeId, "agent", At);
        row.SetResolvedParameters(values, At);
        rows.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([row]));
    }

    private void PeerCommitsWhileThisInstallWaitsForTheLock()
        => locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            CommitInstalledVersionFromAnotherReplica(Candidate);
            return Task.FromResult<IClusterMutex?>(Substitute.For<IClusterMutex>());
        });

    private Task<PluginRepositoryService.UpdateStaging> InitiateAsync(
        IReadOnlyDictionary<string, string?>? parameters = null, IReadOnlyList<string>? adopted = null)
        => Repository().InitiateWorkloadUpdateAsync(
            Guid.NewGuid(), repositoryId, PluginTypeId, Candidate, instanceId,
            new PluginRepositoryService.JudgedWorkloadUpdate(
                new WorkloadWritePrecondition { RequirementsFingerprint = "fp", AttachmentPins = new Dictionary<string, WorkloadAttachmentPin>() },
                new Dictionary<string, WorkloadPrivilegeRequirements>()),
            parameters, adopted, isAutoUpdate: false, [instanceId], default);

    private void CommitInstalledVersionFromAnotherReplica(string version)
    {
        using var peer = new ReeveDbContext(dbOptions);
        peer.PluginInstallations.Single(i => i.PluginTypeId == PluginTypeId).SetInstalledVersion(version, At.AddSeconds(15));
        peer.SaveChanges();
    }

    private PluginRepositoryService Repository()
    {
        var pluginsOptions = Options.Create(new PluginsOptions { CustomPluginsDirectory = Path.GetTempPath() });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["registry.example"] }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(At);

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            Substitute.For<IAuthorizationService>(),
            audit,
            Substitute.For<IPluginInstanceManager>(),
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            locks,
            pluginsOptions,
            clock,
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>(),
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IWasmHotInstaller>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            initiator,
            rows,
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),
            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            Substitute.For<Reeve.Application.Versioning.ICompatibilityEnforcer>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            rollFleet: Substitute.For<Reeve.Application.Abstractions.IPluginRollFleetGate>(),
            activeUpdates: activeUpdates,
            typeActivationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            consentEnforcer: null,
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }
}
