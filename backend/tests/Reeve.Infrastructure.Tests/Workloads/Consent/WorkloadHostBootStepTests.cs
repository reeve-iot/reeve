using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Providers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Consent;

public sealed class WorkloadHostBootStepTests : IDisposable
{
    private const string ModuleId = "acme.zwave";
    private const string WorkloadId = "controller";
    private static readonly DateTimeOffset At = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid SourceId = new("55555555-5555-5555-5555-555555555555");

    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private readonly IWorkloadInstanceRepository rows = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadLifecycleService lifecycle = Substitute.For<IWorkloadLifecycleService>();
    private readonly IWorkloadRequirementsService requirements = Substitute.For<IWorkloadRequirementsService>();
    private readonly IWorkloadConsentEnforcer enforcer = Substitute.For<IWorkloadConsentEnforcer>();
    private readonly Reeve.Infrastructure.Applications.IApplicationConsentEnforcer applicationEnforcer =
        Substitute.For<Reeve.Infrastructure.Applications.IApplicationConsentEnforcer>();
    private readonly IManagedWorkloadSettings managed = Substitute.For<IManagedWorkloadSettings>();
    private readonly IReplicaPhase phase = Substitute.For<IReplicaPhase>();
    private readonly IHostApplicationLifetime lifetime = Substitute.For<IHostApplicationLifetime>();

    public WorkloadHostBootStepTests()
    {
        rows.ListAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([]));
    }

    public void Dispose() => db.Dispose();

    private WorkloadHostBootStep Step()
    {
        var services = new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton(rows)
            .AddSingleton(lifecycle)
            .AddSingleton(requirements)
            .AddSingleton(enforcer)
            .AddSingleton(applicationEnforcer)
            .AddSingleton<Reeve.Infrastructure.Applications.IApplicationTypeCatalog>(new Reeve.Infrastructure.Applications.ApplicationTypeCatalog())
            .AddSingleton(phase)
            .AddScoped<IDeploymentConsentStore>(sp => new GrantDeploymentConsentStore(sp.GetRequiredService<ReeveDbContext>()))
            .AddSingleton<IAttachmentPinBuilder>(new AttachmentPinBuilder())
            .BuildServiceProvider();
        return new WorkloadHostBootStep(services.GetRequiredService<IServiceScopeFactory>(), managed, lifetime, NullLogger<WorkloadHostBootStep>.Instance);
    }

    [Fact]
    public async Task A_boot_pass_that_ran_before_the_managed_selection_was_served_enforces_consent_again_once_the_replica_serves()
    {
        managed.OrchestratorManaged.Returns(true);
        managed.NotServedReason(FeatureKeys.WorkloadOrchestrator).Returns("The active snapshot is not served: the applied snapshots are not loaded yet.");
        var serving = new TaskCompletionSource<ReplicaPhase>(TaskCreationOptions.RunContinuationsAsynchronously);
        phase.Current.Returns(ReplicaPhase.CatchingUp);
        phase.WaitForChangeAsync(ReplicaPhase.CatchingUp, Arg.Any<CancellationToken>()).Returns(serving.Task);
        var step = Step();

        await step.StartAsync(default);
        await enforcer.Received(1).EnforceAllAsync(Arg.Any<CancellationToken>());
        serving.SetResult(ReplicaPhase.Serving);
        await step.StopAsync(default);

        await enforcer.Received(2).EnforceAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_boot_pass_that_ran_before_only_the_managed_provider_list_was_served_runs_whole_again_once_the_replica_serves()
    {
        SeedRows(Row());
        managed.ProvidersManaged.Returns(true);
        managed.NotServedReason(FeatureKeys.WorkloadProviders).Returns("The active snapshot is not served: the applied snapshots are not loaded yet.");
        managed.NotServedReason(FeatureKeys.WorkloadOrchestrator).Returns((string?)null);
        var serving = new TaskCompletionSource<ReplicaPhase>(TaskCreationOptions.RunContinuationsAsynchronously);
        phase.Current.Returns(ReplicaPhase.CatchingUp);
        phase.WaitForChangeAsync(ReplicaPhase.CatchingUp, Arg.Any<CancellationToken>()).Returns(serving.Task);
        var enforcements = 0;
        var rerun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        enforcer.EnforceAllAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref enforcements) == 2) rerun.TrySetResult();
            return Task.CompletedTask;
        });
        var step = Step();

        await step.StartAsync(default);
        await lifecycle.Received(1).AdoptGroupAsync(ModuleId, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        serving.SetResult(ReplicaPhase.Serving);
        await rerun.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await step.StopAsync(default);

        await lifecycle.Received(2).AdoptGroupAsync(ModuleId, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await rows.Received(4).ListAllAsync(Arg.Any<CancellationToken>());
        await enforcer.Received(2).EnforceAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_held_boot_pass_that_cannot_hold_a_module_stops_the_replica()
    {
        managed.OrchestratorManaged.Returns(true);
        managed.NotServedReason(FeatureKeys.WorkloadOrchestrator).Returns("The active snapshot is not served: the applied snapshots are not loaded yet.");
        var serving = new TaskCompletionSource<ReplicaPhase>(TaskCreationOptions.RunContinuationsAsynchronously);
        phase.Current.Returns(ReplicaPhase.CatchingUp);
        phase.WaitForChangeAsync(ReplicaPhase.CatchingUp, Arg.Any<CancellationToken>()).Returns(serving.Task);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lifetime.When(l => l.StopApplication()).Do(_ => stopped.TrySetResult());
        var passes = 0;
        enforcer.EnforceAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Interlocked.Increment(ref passes) == 1
            ? Task.CompletedTask
            : Task.FromException(new WorkloadConsentHoldFailedException([ModuleId])));
        var step = Step();

        await step.StartAsync(default);
        lifetime.DidNotReceive().StopApplication();
        serving.SetResult(ReplicaPhase.Serving);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await step.StopAsync(default);

        lifetime.Received(1).StopApplication();
    }

    [Fact]
    public async Task A_boot_pass_that_was_held_waits_no_longer_than_the_replica_stops()
    {
        managed.OrchestratorManaged.Returns(true);
        managed.NotServedReason(FeatureKeys.WorkloadOrchestrator).Returns("The active snapshot is not served: the applied snapshots are not loaded yet.");
        phase.Current.Returns(ReplicaPhase.CatchingUp);
        phase.WaitForChangeAsync(ReplicaPhase.CatchingUp, Arg.Any<CancellationToken>()).Returns(call =>
        {
            var never = new TaskCompletionSource<ReplicaPhase>(TaskCreationOptions.RunContinuationsAsynchronously);
            call.ArgAt<CancellationToken>(1).Register(() => never.TrySetCanceled());
            return never.Task;
        });
        var step = Step();

        await step.StartAsync(default);
        await step.StopAsync(default);

        await enforcer.Received(1).EnforceAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_boot_pass_that_served_the_managed_selection_enforces_consent_once()
    {
        managed.OrchestratorManaged.Returns(true);
        managed.NotServedReason(FeatureKeys.WorkloadOrchestrator).Returns((string?)null);
        var step = Step();

        await step.StartAsync(default);
        await step.StopAsync(default);

        await enforcer.Received(1).EnforceAllAsync(Arg.Any<CancellationToken>());
        _ = phase.DidNotReceive().Current;
    }

    [Fact]
    public async Task Each_module_with_workloads_is_adopted_once_at_the_source_and_version_Reeve_records()
    {
        SeedGrant(installedVersion: "1.4.0");
        SeedRows(Row(), Row("sidecar", moduleId: "ACME.ZWAVE"), Row(moduleId: "acme.other"));

        await Step().StartAsync(default);

        await lifecycle.Received(1).AdoptGroupAsync(ModuleId, SourceId.ToString("D"), "1.4.0", Arg.Any<CancellationToken>());
        await lifecycle.Received(1).AdoptGroupAsync(
            "acme.other", PluginGrant.BundledRepositoryId.ToString("D"), null, Arg.Any<CancellationToken>());
        await lifecycle.ReceivedWithAnyArgs(2).AdoptGroupAsync(default!, default!, default, default);
    }

    [Fact]
    public async Task An_application_is_not_adopted_as_a_module_and_its_consent_is_enforced_after_the_modules()
    {
        SeedRows(Row(), Row("matter-bridge", moduleId: "matter-bridge"));

        await Step().StartAsync(default);

        await lifecycle.DidNotReceive().AdoptGroupAsync("matter-bridge", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        Received.InOrder(() =>
        {
            enforcer.EnforceAllAsync(Arg.Any<CancellationToken>());
            applicationEnforcer.EnforceAllAsync(Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task A_disagreeing_module_row_does_not_stop_the_boot()
    {
        SeedRows(Row());
        lifecycle.AdoptGroupAsync(ModuleId, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadGroupAdoptOutcome.VersionMismatch);

        await Step().StartAsync(default);

        await enforcer.Received(1).EnforceAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_unpinned_row_is_pinned_from_the_consented_names()
    {
        SeedGrant(names: ["lan-b", "lan-a"]);
        var row = Row();
        SeedRows(row);
        Resolves(row, WorkloadNetworkMode.OperatorNetwork);

        await Step().StartAsync(default);

        Received.InOrder(() =>
        {
            lifecycle.AdoptGroupAsync(ModuleId, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
            lifecycle.PinAttachmentAsync(row.Id, Arg.Any<WorkloadAttachmentPin?>(), Arg.Any<CancellationToken>());
            enforcer.EnforceAllAsync(Arg.Any<CancellationToken>());
        });
        var pinned = lifecycle.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(IWorkloadLifecycleService.PinAttachmentAsync))
            .GetArguments()[1];
        pinned.Should().BeEquivalentTo(new
        {
            Mode = WorkloadNetworkMode.OperatorNetwork,
            AttachmentNames = new[] { "lan-b", "lan-a" },
        }, options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task A_lost_race_while_pinning_reloads_and_retries_before_enforcement()
    {
        SeedGrant(names: ["iot-vlan"]);
        var row = Row();
        SeedRows(row);
        Resolves(row, WorkloadNetworkMode.OperatorNetwork);
        rows.ReloadAsync(row.Id, Arg.Any<CancellationToken>()).Returns(row);
        lifecycle.PinAttachmentAsync(row.Id, Arg.Any<WorkloadAttachmentPin>(), Arg.Any<CancellationToken>())
            .Returns(
                _ => throw new WorkloadConcurrencyConflictException("lost race") { EntityId = row.Id },
                _ => Task.FromResult(true));

        await Step().StartAsync(default);

        await rows.Received(1).ReloadAsync(row.Id, Arg.Any<CancellationToken>());
        await lifecycle.Received(2).PinAttachmentAsync(
            row.Id, Arg.Any<WorkloadAttachmentPin>(), Arg.Any<CancellationToken>());
        await enforcer.Received(1).EnforceAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_pin_retry_does_not_apply_the_names_after_the_row_moves_off_the_operator_network()
    {
        SeedGrant(names: ["iot-vlan"]);
        var row = Row();
        SeedRows(row);
        rows.GetByIdAsync(row.Id, Arg.Any<CancellationToken>()).Returns(row);
        rows.ReloadAsync(row.Id, Arg.Any<CancellationToken>()).Returns(row);
        var reads = 0;
        requirements.ForParameterEditAsync(row.Id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(async _ => RequirementsFor(reads++ == 0
                ? WorkloadNetworkMode.OperatorNetwork
                : WorkloadNetworkMode.Cluster));
        lifecycle.PinAttachmentAsync(row.Id, Arg.Any<WorkloadAttachmentPin>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new WorkloadConcurrencyConflictException("lost race") { EntityId = row.Id });

        await Step().StartAsync(default);

        await lifecycle.Received(1).PinAttachmentAsync(row.Id, Arg.Any<WorkloadAttachmentPin>(), Arg.Any<CancellationToken>());
        await enforcer.Received(1).EnforceAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_exhausted_pin_does_not_skip_other_pins_or_boot_enforcement()
    {
        SeedGrant(names: ["iot-vlan"]);
        var failed = Row();
        var following = Row();
        SeedRows(failed, following);
        Resolves(failed, WorkloadNetworkMode.OperatorNetwork);
        Resolves(following, WorkloadNetworkMode.OperatorNetwork);
        rows.ReloadAsync(failed.Id, Arg.Any<CancellationToken>()).Returns(failed);
        rows.ReloadAsync(following.Id, Arg.Any<CancellationToken>()).Returns(following);
        lifecycle.PinAttachmentAsync(failed.Id, Arg.Any<WorkloadAttachmentPin>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new WorkloadConcurrencyConflictException("lost race") { EntityId = failed.Id });

        await Step().StartAsync(default);

        await lifecycle.Received(3).PinAttachmentAsync(failed.Id, Arg.Any<WorkloadAttachmentPin>(), Arg.Any<CancellationToken>());
        await lifecycle.Received(1).PinAttachmentAsync(following.Id, Arg.Any<WorkloadAttachmentPin>(), Arg.Any<CancellationToken>());
        await enforcer.Received(1).EnforceAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_row_that_resolves_off_an_operator_network_is_not_pinned()
    {
        SeedGrant(names: ["iot-vlan"]);
        var row = Row();
        SeedRows(row);
        Resolves(row, WorkloadNetworkMode.Cluster);

        await Step().StartAsync(default);

        await lifecycle.DidNotReceiveWithAnyArgs().PinAttachmentAsync(default, default, default);
    }

    [Fact]
    public async Task A_row_already_pinned_or_terminating_is_left_alone()
    {
        SeedGrant(names: ["iot-vlan"]);
        var pinned = Row();
        pinned.PinAttachment(new WorkloadAttachmentPin { Mode = WorkloadNetworkMode.OperatorNetwork, AttachmentNames = ["older"] }, At);
        var terminating = Row();
        terminating.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, At);
        SeedRows(pinned, terminating);
        Resolves(pinned, WorkloadNetworkMode.OperatorNetwork);
        Resolves(terminating, WorkloadNetworkMode.OperatorNetwork);

        await Step().StartAsync(default);

        await lifecycle.DidNotReceiveWithAnyArgs().PinAttachmentAsync(default, default, default);
        await requirements.DidNotReceiveWithAnyArgs().ForParameterEditAsync(default, default!, default);
    }

    [Fact]
    public async Task Without_consented_names_nothing_is_read_or_pinned()
    {
        SeedGrant(names: []);
        var noNames = Row();
        var unnamed = Row("sidecar");
        SeedRows(noNames, unnamed);
        Resolves(noNames, WorkloadNetworkMode.OperatorNetwork);
        Resolves(unnamed, WorkloadNetworkMode.OperatorNetwork);

        await Step().StartAsync(default);

        await lifecycle.DidNotReceiveWithAnyArgs().PinAttachmentAsync(default, default, default);
        await requirements.DidNotReceiveWithAnyArgs().ForParameterEditAsync(default, default!, default);
    }

    [Fact]
    public async Task Consented_names_on_a_grant_that_no_longer_permits_deployment_are_not_pinned()
    {
        SeedGrant(names: ["iot-vlan"], permitsDeployment: false);
        var row = Row();
        SeedRows(row);
        Resolves(row, WorkloadNetworkMode.OperatorNetwork);

        await Step().StartAsync(default);

        await lifecycle.DidNotReceiveWithAnyArgs().PinAttachmentAsync(default, default, default);
    }

    [Theory]
    [InlineData(WorkloadRequirementsStatus.NotFound)]
    [InlineData(WorkloadRequirementsStatus.Invalid)]
    public async Task A_row_whose_requirements_cannot_be_read_is_not_pinned(WorkloadRequirementsStatus status)
    {
        SeedGrant(names: ["iot-vlan"]);
        var row = Row();
        SeedRows(row);
        requirements.ForParameterEditAsync(row.Id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(status == WorkloadRequirementsStatus.NotFound
                ? WorkloadRequirementsResult.NotFound("gone (test)")
                : WorkloadRequirementsResult.Invalid("bad (test)"));

        await Step().StartAsync(default);

        await lifecycle.DidNotReceiveWithAnyArgs().PinAttachmentAsync(default, default, default);
    }

    [Fact]
    public async Task A_row_the_requirements_do_not_name_is_not_pinned()
    {
        SeedGrant(names: ["iot-vlan"]);
        var row = Row();
        SeedRows(row);
        Resolves(row, WorkloadNetworkMode.OperatorNetwork, workloadId: "another");

        await Step().StartAsync(default);

        await lifecycle.DidNotReceiveWithAnyArgs().PinAttachmentAsync(default, default, default);
    }

    [Fact]
    public async Task A_failing_adoption_is_logged_and_consent_is_still_enforced()
    {
        SeedRows(Row());
        lifecycle.AdoptGroupAsync(default!, default!, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("db down (test)"));

        await Step().StartAsync(default);

        await enforcer.Received(1).EnforceAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_consent_enforcement_that_could_not_hold_a_module_fails_the_boot()
    {
        enforcer.EnforceAllAsync(default).ThrowsAsyncForAnyArgs(new WorkloadConsentHoldFailedException([ModuleId]));

        var act = () => Step().StartAsync(default);

        (await act.Should().ThrowAsync<WorkloadConsentHoldFailedException>()).Which.ModuleIds.Should().Equal(ModuleId);
    }

    [Fact]
    public async Task Cancellation_stops_the_boot()
    {
        enforcer.EnforceAllAsync(default).ThrowsAsyncForAnyArgs(new OperationCanceledException());

        var act = () => Step().StartAsync(default);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Stopping_does_nothing()
    {
        await Step().StopAsync(default);

        lifecycle.ReceivedCalls().Should().BeEmpty();
        enforcer.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task The_recorded_source_is_the_preferred_grant_even_one_that_lost_the_deploy_code()
    {
        SeedGrant(installedVersion: "2.0.0", permitsDeployment: false);

        (await WorkloadInstallSource.ResolveAsync(db, ModuleId, CancellationToken.None)).Should().Be((SourceId.ToString("D"), "2.0.0"));
    }

    [Fact]
    public async Task A_bundled_grant_records_no_version()
    {
        db.PluginGrants.Add(new PluginGrant(
            PluginGrant.BundledRepositoryId, ModuleId, [PluginPermissions.WorkloadsDeploy], [], [], At, installedVersion: "9.9.9"));
        db.SaveChanges();

        (await WorkloadInstallSource.ResolveAsync(db, ModuleId, default))
            .Should().Be((PluginGrant.BundledRepositoryId.ToString("D"), (string?)null));
    }

    [Fact]
    public async Task Without_a_grant_the_latest_installation_is_the_source()
    {
        var older = Guid.NewGuid();
        var newer = Guid.NewGuid();
        db.PluginInstallations.Add(new PluginInstallation(older, ModuleId, "1.0.0", Guid.NewGuid(), At));
        db.PluginInstallations.Add(new PluginInstallation(newer, ModuleId, "1.1.0", Guid.NewGuid(), At.AddDays(1)));
        db.SaveChanges();

        (await WorkloadInstallSource.ResolveAsync(db, ModuleId, default)).Should().Be((newer.ToString("D"), "1.1.0"));
    }

    [Fact]
    public async Task With_nothing_recorded_the_module_is_bundled()
    {
        (await WorkloadInstallSource.ResolveAsync(db, ModuleId, default))
            .Should().Be((PluginGrant.BundledRepositoryId.ToString("D"), (string?)null));
    }

    private static WorkloadInstance Row(string workloadId = WorkloadId, string moduleId = ModuleId)
        => WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), moduleId, workloadId, At);

    private void SeedRows(params WorkloadInstance[] seeded)
    {
        rows.ListAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(seeded));
        foreach (var row in seeded)
        {
            rows.GetByIdAsync(row.Id, Arg.Any<CancellationToken>()).Returns(row);
        }
    }

    private void Resolves(WorkloadInstance row, WorkloadNetworkMode mode, string workloadId = WorkloadId)
        => requirements.ForParameterEditAsync(row.Id, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns(RequirementsFor(mode, workloadId));

    private static WorkloadRequirementsResult RequirementsFor(WorkloadNetworkMode mode, string workloadId = WorkloadId)
        => WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
            {
                After = new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
                {
                    [workloadId] = new() { Kind = WorkloadKind.SingleNode, NetworkMode = mode },
                },
                Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
                AddedWorkloadIds = [],
                RemovedWorkloadIds = [],
                Fingerprint = "fp-boot",
            });

    private void SeedGrant(
        string installedVersion = "1.0.0", bool permitsDeployment = true,
        IReadOnlyList<string>? names = null)
    {
        var grant = new PluginGrant(
            SourceId, ModuleId, permitsDeployment ? [PluginPermissions.WorkloadsDeploy] : [], [], [], At, installedVersion: installedVersion);
        if (names is not null)
        {
            grant.SetConsentedProfile(new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
            {
                [WorkloadId] = new() { Kind = WorkloadKind.SingleNode, NetworkMode = WorkloadNetworkMode.OperatorNetwork },
            })
            {
                AttachmentNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [WorkloadId] = names },
            }, At);
        }

        db.PluginGrants.Add(grant);
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }
}
