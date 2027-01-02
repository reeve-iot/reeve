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
    private readonly Guid repositoryId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();

    public PluginRepositoryServiceWorkloadUpdateRaceTests()
    {
        db = new ReeveDbContext(dbOptions);
        db.PluginInstances.Add(new PluginInstance(instanceId, PluginTypeId, "Matter", isEnabled: true, At));
        db.PluginInstallations.Add(new PluginInstallation(repositoryId, PluginTypeId, Installed, Guid.NewGuid(), At));
        db.SaveChanges();
        db.ChangeTracker.Clear();

        rows.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                [WorkloadInstance.Create(Guid.NewGuid(), instanceId, PluginTypeId, "agent", At)]));
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task An_update_to_a_version_a_peer_committed_after_the_baseline_was_read_is_answered_as_installed()
    {
        CommitInstalledVersionFromAnotherReplica(Candidate);

        (await LandedAsync()).Should().Be(UpdateStagingAnswer.AlreadyInstalled);
    }

    [Fact]
    public async Task A_peer_commit_with_the_update_still_running_is_left_to_the_initiator()
    {
        CommitInstalledVersionFromAnotherReplica(Candidate);
        activeUpdates.ForInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());

        (await LandedAsync(new Dictionary<string, string?> { ["port"] = "5541" })).Should().BeNull();
    }

    [Fact]
    public async Task A_peer_commit_that_has_finished_does_not_swallow_parameters_the_operator_sent()
    {
        CommitInstalledVersionFromAnotherReplica(Candidate);

        (await LandedAsync(new Dictionary<string, string?> { ["port"] = "5541" }))
            .Should().Be(UpdateStagingAnswer.InstalledButParametersNotApplied);
    }

    [Fact]
    public async Task A_peer_commit_that_has_finished_does_not_swallow_adopted_resources_either()
    {
        CommitInstalledVersionFromAnotherReplica(Candidate);

        (await LandedAsync(adopted: ["data"])).Should().Be(UpdateStagingAnswer.InstalledButParametersNotApplied);
    }

    [Fact]
    public async Task A_version_that_is_not_installed_is_not_answered_as_landed()
    {
        (await LandedAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_record_of_another_type_at_the_version_says_nothing_about_this_one()
    {
        db.PluginInstallations.Add(new PluginInstallation(repositoryId, "acme.other", Candidate, Guid.NewGuid(), At));
        await db.SaveChangesAsync();

        (await LandedAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_record_at_the_version_from_another_repository_is_not_this_repositorys_install()
    {
        var otherRepository = Guid.NewGuid();
        var other = await db.PluginInstallations.SingleAsync(i => i.PluginTypeId == PluginTypeId);
        db.PluginInstallations.Remove(other);
        db.PluginInstallations.Add(new PluginInstallation(otherRepository, PluginTypeId, Candidate, Guid.NewGuid(), At));
        await db.SaveChangesAsync();

        (await LandedAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Parameters_the_workloads_already_hold_are_not_an_edit_after_the_version_landed()
    {
        CommitInstalledVersionFromAnotherReplica(Candidate);
        HoldParameters(new Dictionary<string, string> { ["port"] = "5540", ["token"] = "s3cret", ["unrelated"] = "x" });

        var answer = await LandedAsync(new Dictionary<string, string?> { ["port"] = "5540", ["token"] = "***" });

        answer.Should().Be(UpdateStagingAnswer.AlreadyInstalled);
    }

    [Fact]
    public async Task A_changed_parameter_after_the_version_landed_is_not_swallowed()
    {
        CommitInstalledVersionFromAnotherReplica(Candidate);
        HoldParameters(new Dictionary<string, string> { ["port"] = "5540" });

        var answer = await LandedAsync(new Dictionary<string, string?> { ["port"] = "5541" });

        answer.Should().Be(UpdateStagingAnswer.InstalledButParametersNotApplied);
    }

    [Fact]
    public async Task A_parameter_no_workload_holds_is_not_swallowed()
    {
        CommitInstalledVersionFromAnotherReplica(Candidate);
        HoldParameters(new Dictionary<string, string> { ["port"] = "5540" });

        var answer = await LandedAsync(new Dictionary<string, string?> { ["port"] = "5540", ["existingClaim.data"] = "pvc-1" });

        answer.Should().Be(UpdateStagingAnswer.InstalledButParametersNotApplied);
    }

    [Fact]
    public void Parameters_not_applied_to_a_landed_version_surface_as_the_refusal_the_api_maps_to_409()
    {
        var refusal = PluginWorkloadUpdateStager.RefusalFor(
            UpdateStagingAnswer.InstalledButParametersNotApplied, PluginTypeId, Candidate);

        refusal!.Reason.Should().Be(PluginInstallFailedException.InstallInProgressReason);
        PluginWorkloadUpdateStager.RefusalFor(UpdateStagingAnswer.AlreadyInstalled, PluginTypeId, Candidate).Should().BeNull();
    }

    private void HoldParameters(IReadOnlyDictionary<string, string> values)
    {
        var row = WorkloadInstance.Create(Guid.NewGuid(), instanceId, PluginTypeId, "agent", At);
        row.SetResolvedParameters(values.ToDictionary(pair => pair.Key, pair => (string?)pair.Value), At);
        rows.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([row]));
    }

    private Task<UpdateStagingAnswer?> LandedAsync(
        IReadOnlyDictionary<string, string?>? parameters = null, IReadOnlyList<string>? adopted = null)
        => Repository().WorkloadUpdates.LandedAnswerAsync(
            repositoryId, PluginTypeId, Candidate, instanceId, [instanceId], parameters, adopted, default);

    private void CommitInstalledVersionFromAnotherReplica(string version)
    {
        using var peer = new ReeveDbContext(dbOptions);
        peer.PluginInstallations.Single(i => i.PluginTypeId == PluginTypeId).SetInstalledVersion(version, At.AddSeconds(15));
        peer.SaveChanges();
    }

    private PluginRepositoryService Repository()
    {
        var pluginsOptions = Options.Create(new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["registry.example"] }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(At);

        return new PluginRepositoryService(
            db,
            NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            Substitute.For<IAuthorizationService>(),
            audit,
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            pluginsOptions,
            clock,
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>(),
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IPluginTypeView>(),
            Reeve.Tests.Shared.TestPluginRegistry.Of(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            initiator,
            rows,
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),
            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            activeUpdates: activeUpdates,
            consentEnforcer: null,
            operations: new Reeve.Tests.Shared.StoredPluginOperations(db),
            poolCheck: Reeve.Tests.Shared.TestPoolChecks.Accepting,
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), workloadWrites: new Reeve.Infrastructure.Tests.Workloads.Consent.UntransactedWorkloadWrites(), reconcileNudge: NSubstitute.Substitute.For<Reeve.Workloads.Abstractions.IWorkloadReconcileNudge>());
    }
}
