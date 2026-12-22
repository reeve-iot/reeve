#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowRunProductionTests : IAsyncLifetime
{
    private const string Probe = ProbeLeafBlock.TypeId;
    private const string Privileged = PrivilegedProbeBlock.TypeId;
    private const string Wait = WaitBlock.DefaultTypeId;

    private static readonly (string, string)[] AroundAWait = [("a", Probe), ("w", Wait), ("b", Probe)];

    private static readonly (string, string)[] PrivilegedAfterAWait = [("a", Probe), ("w", Wait), ("p", Privileged)];

    private WorkflowRunWorld world = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (world is not null)
        {
            await world.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_run_on_a_stored_version_goes_on_after_its_grain_was_deactivated()
    {
        var id = await ParkAsync(AroundAWait);
        await world.DeactivateAsync(world.Cluster.Silos[0], id);

        await DeliverAsync(id);

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.StepNodesAsync(id)).Should().Equal("a", "w", "b");
    }

    [Fact]
    public async Task A_pinned_version_whose_program_differs_ends_the_run_by_name()
    {
        var id = await ParkAsync(AroundAWait);
        await world.RewriteVersionAsync(world.WorkflowId, [("a", Probe), ("w", Wait), ("b", Probe), ("c", Probe)]);
        await world.DeactivateAsync(world.Cluster.Silos[0], id);

        await DeliverAsync(id);

        await FailedByAsync(id, RunImageRules.ProgramMismatch);
        world.Board.CountOf("b").Should().Be(0);
    }

    [Fact]
    public async Task A_pinned_version_that_no_longer_compiles_ends_the_run_by_name()
    {
        var id = await ParkAsync(AroundAWait);
        await world.RewriteVersionAsync(world.WorkflowId, [("a", Probe), ("a", Probe)]);
        await world.DeactivateAsync(world.Cluster.Silos[0], id);

        await DeliverAsync(id);

        await FailedByAsync(id, RunImageRules.ProgramMismatch);
    }

    [Fact]
    public async Task A_run_whose_version_no_longer_belongs_to_its_workflow_ends_by_name()
    {
        var id = await ParkAsync(AroundAWait, callee: [("c", Probe)]);
        await world.MoveVersionToTheCalleeAsync(world.WorkflowId);
        await world.DeactivateAsync(world.Cluster.Silos[0], id);

        await DeliverAsync(id);

        await FailedByAsync(id, RunImageRules.ProgramMismatch);
    }

    [Fact]
    public async Task A_run_whose_callee_version_is_gone_ends_by_name()
    {
        var id = await ParkAsync([("w", Wait), ("s", "SubWorkflow")], callee: [("c", Probe)]);
        await world.DeleteVersionAsync(world.CalleeId);
        await world.DeactivateAsync(world.Cluster.Silos[0], id);

        await DeliverAsync(id);

        await FailedByAsync(id, RunImageRules.ProgramMismatch);
        (await world.LogAsync(id)).ErrorMessage.Should().Contain(world.CalleeId.ToString());
        world.Board.CountOf("c").Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_owner_who_lost_the_scripting_permission_during_a_park_ends_the_run_before_its_next_block(bool activationGone)
    {
        var id = await ParkAsync(PrivilegedAfterAWait);

        await RevokeAndWakeAsync(id, WorkflowRunWorld.Owner, activationGone);

        await DeniedAsync(id, "p");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_callee_owner_who_lost_the_scripting_permission_during_a_park_ends_the_whole_run(bool activationGone)
    {
        var id = await ParkAsync([("w", Wait), ("s", "SubWorkflow")], callee: [("p", Privileged)]);

        await RevokeAndWakeAsync(id, WorkflowRunWorld.CalleeOwner, activationGone);

        await DeniedAsync(id, "p");
    }

    [Fact]
    public async Task A_block_not_registered_at_activation_is_tried_again_and_the_run_goes_on_when_it_is_back()
    {
        var id = await SleepBeforeALateBlockAsync();
        await world.DeactivateAsync(world.Cluster.Silos[0], id);
        world.RemoveLateBlock();
        await MissedAsync(2);
        (await world.RowAsync(id)).State.Should().Be(MachineRunState.Parked);

        world.RestoreLateBlock();
        world.Clock.Advance(TimeSpan.FromHours(11));

        await world.Grain(world.Cluster.Silos[0], id).AsReference<IRemindable>().ReceiveReminder(WorkflowRunSchedule.WakeReminder, default);
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.CountOf("l").Should().Be(1);
    }

    [Fact]
    public async Task A_version_that_compiled_again_is_given_the_whole_give_up_the_next_time()
    {
        var id = await SleepBeforeALateBlockAsync();
        await world.DeactivateAsync(world.Cluster.Silos[0], id);
        world.RemoveLateBlock();
        await MissedAsync(2);
        world.RestoreLateBlock();
        await world.Grain(world.Cluster.Silos[0], id).AsReference<IRemindable>().ReceiveReminder(WorkflowRunSchedule.BackstopReminder, default);
        world.Clock.Advance(TimeSpan.FromMinutes(90));

        world.RemoveLateBlock();
        await world.DeactivateAsync(world.Cluster.Silos[0], id);
        await MissedAsync(3);

        (await world.RowAsync(id)).State.Should().Be(MachineRunState.Parked);
    }

    [Fact]
    public async Task A_block_still_not_registered_when_the_give_up_passes_ends_the_run_by_name()
    {
        var id = await SleepBeforeALateBlockAsync();
        await world.DeactivateAsync(world.Cluster.Silos[0], id);
        world.RemoveLateBlock();
        await MissedAsync(2);
        (await world.RowAsync(id)).State.Should().Be(MachineRunState.Parked);

        world.Clock.Advance(TimeSpan.FromHours(2));

        await FailedByAsync(id, MachineRules.BlockNotRegistered);
        world.Board.CountOf("l").Should().Be(0);
    }

    [Fact]
    public async Task A_link_root_hands_a_callee_that_does_not_compile_to_the_caller_and_is_null_without_its_version()
    {
        world = await WorkflowRunWorld.StartAsync(
            0, [("s", "SubWorkflow")], new WorkflowRunWorldSettings { StoredPrograms = true, Callee = [("c", Probe)] });
        await using var main = world.HostProvider("front-door");
        var roots = main.GetRequiredService<WorkflowLinkRoots>();
        var refused = new List<WorkflowVersionRefusal>();
        Exception Refuse(WorkflowVersionRefusal refusal)
        {
            refused.Add(refusal);
            return new InvalidOperationException("refused by the caller");
        }

        var root = (await roots.BuildAsync(world.WorkflowId, world.Pins, Refuse, CancellationToken.None))!;
        await world.RewriteVersionAsync(world.CalleeId, [("c", Probe), ("c", Probe)]);
        var load = async () => await root.Callees.LoadAsync(world.CalleeId, world.VersionOf(world.CalleeId), CancellationToken.None);

        await load.Should().ThrowAsync<InvalidOperationException>().WithMessage("refused by the caller");
        refused.Should().ContainSingle().Which.Should().Match<WorkflowVersionRefusal>(
            refusal => refusal.WorkflowId == world.CalleeId && refusal.VersionId == world.VersionOf(world.CalleeId));
        var unknown = new Dictionary<Guid, Guid> { [world.WorkflowId] = Guid.NewGuid() };
        (await roots.BuildAsync(world.WorkflowId, unknown, Refuse, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_silo_started_by_the_launcher_runs_both_boot_sweeps()
    {
        world = await WorkflowRunWorld.StartAsync(1, AroundAWait, new WorkflowRunWorldSettings { StoredPrograms = true });
        world.Waits.Trigger("w", ["k"], TimeSpan.FromHours(1));
        var parked = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], parked).Run();
        await world.ParkedAsync(parked);
        await world.Cluster.StopGracefullyAsync(world.Cluster.Silos[0]);
        var admitted = await world.AdmitAsync(reconcile: false);
        world.Clock.Advance(TimeSpan.FromHours(2));
        await using var main = world.HostProvider("launched");

        await using var silo = await world.Cluster.LaunchAsync(main, "launched");

        (await world.FinishedAsync(parked)).Outcome.Should().Be(MachineRunOutcome.Completed);
        await world.UntilAsync(admitted, row => row.State == MachineRunState.Parked, "the admitted run was not granted");
    }

    private async Task<Guid> ParkAsync((string, string)[] nodes, (string, string)[]? callee = null)
    {
        world = await WorkflowRunWorld.StartAsync(
            1, nodes, new WorkflowRunWorldSettings { StoredPrograms = true, Callee = callee });
        world.Waits.Trigger("w", ["k"]);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await world.ParkedAsync(id);
        return id;
    }

    private async Task<Guid> SleepBeforeALateBlockAsync()
    {
        world = await WorkflowRunWorld.StartAsync(
            1, [("w", Wait), ("l", ProbeLeafBlock.LateTypeId)], new WorkflowRunWorldSettings { StoredPrograms = true });
        world.Waits.Until("w", world.Clock, TimeSpan.FromHours(10));
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await world.ParkedAsync(id);
        await world.ReminderStoredAsync(WorkflowRunSchedule.BackstopReminder);
        return id;
    }

    private async Task MissedAsync(int times)
    {
        var from = world.MissingBlocks.GetValueOrDefault(ProbeLeafBlock.LateTypeId);
        await Spin.UntilAsync(
            () => Task.FromResult(world.MissingBlocks.GetValueOrDefault(ProbeLeafBlock.LateTypeId) >= from + times),
            WorkflowRunWorld.Generous,
            "the missing block was not asked for again");
    }

    private async Task DeliverAsync(Guid id) =>
        await world.Grain(world.Cluster.Silos[0], id).Deliver(
            new WorkflowRunDelivery("k", (await world.RowAsync(id)).WaitSequence, null, null));

    private async Task RevokeAndWakeAsync(Guid id, Guid owner, bool activationGone)
    {
        if (activationGone)
        {
            await world.DeactivateAsync(world.Cluster.Silos[0], id);
        }

        world.Permissions.Revoke(owner);
        await DeliverAsync(id);
    }

    private async Task DeniedAsync(Guid id, string neverRan)
    {
        await FailedByAsync(id, WorkflowAbandonmentReasons.ScriptingDenied);
        world.Board.CountOf(neverRan).Should().Be(0);
        world.Audits.Events.Should().Contain(entry => entry.Kind == WorkflowAuditEventKinds.ScriptingDenied && entry.SubjectId == id);
    }

    private async Task FailedByAsync(Guid id, string code)
    {
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Failed);
        (await world.LogAsync(id)).Status.Should().Be(WorkflowExecutionStatus.Failed);
        (await world.FailureCodeAsync(id)).Should().Be(code);
    }
}
