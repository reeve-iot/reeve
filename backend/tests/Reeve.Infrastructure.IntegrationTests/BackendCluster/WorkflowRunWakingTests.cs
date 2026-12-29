using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orleans;
using Orleans.Runtime;
using Reeve.Application.Authorization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Waking;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowRunWakingTests : IAsyncLifetime
{
    private const string Probe = ProbeLeafBlock.TypeId;
    private const string Late = ProbeLeafBlock.LateTypeId;
    private const string Wait = WaitBlock.DefaultTypeId;

    private static readonly Guid Trigger = Guid.Parse("7a1c2d3e-4a5b-4c6d-8e9f-0a1b2c3d4e5f");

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
    public async Task A_fire_found_through_the_index_finishes_a_run_whose_grain_was_deactivated_with_its_payload()
    {
        var id = await ParkAsync([("w", Wait), ("b", Probe)], new WorkflowRunWorldSettings { StoredPrograms = true });
        await world.DeactivateAsync(world.Cluster.Silos[0], id);

        var woken = await FireAsync(Waker(1), "hello-payload");

        woken.Should().Equal(id);
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.StepOutputsAsync(id, "w")).Should().Contain("hello-payload");
    }

    [Fact]
    public async Task A_fire_looked_up_before_a_run_of_the_same_trigger_parks_does_not_wake_it_and_the_next_one_does()
    {
        var first = await ParkAsync([("w", Wait), ("b", Probe)]);
        var later = await world.AdmitAsync();

        var woken = await FireAsync(Waker(0), "one");
        await world.Grain(world.Cluster.Silos[0], later).Run();
        await world.ParkedAsync(later);

        woken.Should().Equal(first);
        await world.FinishedAsync(first);
        (await world.RowAsync(later)).State.Should().Be(MachineRunState.Parked);
        (await FireAsync(Waker(1), "two")).Should().Equal(later);
        (await world.FinishedAsync(later)).Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task Two_fires_that_looked_up_the_same_wait_pass_only_that_wait()
    {
        var key = Trigger.ToString("D");
        world = await WorkflowRunWorld.StartAsync(2, [("w", Wait), ("x", Wait), ("b", Probe)], new WorkflowRunWorldSettings { Traced = true });
        world.Waits.Trigger("w", [key]).Trigger("x", [key]);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var first = await world.ParkedAsync(id);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var looked = new[] { new TaskCompletionSource(), new TaskCompletionSource() };

        var fires = looked.Select((found, index) => Waker(index).FireAsync(
            Trigger,
            () => null,
            async _ =>
            {
                found.SetResult();
                await release.Task;
                return true;
            },
            CancellationToken.None)).ToArray();
        await Task.WhenAll(looked.Select(found => found.Task)).WaitAsync(WorkflowRunWorld.Generous);
        release.SetResult();
        await Task.WhenAll(fires);

        await Spin.UntilAsync(
            () => Task.FromResult(world.Trace.DeliveriesOf(id) == 2), WorkflowRunWorld.Generous, "both deliveries did not arrive");
        var second = await world.UntilAsync(
            id,
            row => row.State == MachineRunState.Parked && row.WaitSequence > first.WaitSequence,
            "the run did not reach the second wait");
        (await world.StepNodesAsync(id)).Should().Equal("w");
        second.WaitSequence.Should().Be(first.WaitSequence + 1);
        (await FireAsync(Waker(0), "third")).Should().Equal(id);
        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.StepNodesAsync(id)).Should().Equal("w", "x", "b");
    }

    [Fact]
    public async Task A_report_wakes_a_predicate_wait_only_while_the_owner_may_view_the_device_and_carries_the_value_across_silos()
    {
        var allowed = false;
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.FilterViewersAsync(Arg.Any<IReadOnlyCollection<DeviceViewer>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlySet<DeviceViewer>>(
                allowed ? call.Arg<IReadOnlyCollection<DeviceViewer>>().ToHashSet() : []));
        world = await WorkflowRunWorld.StartAsync(
            2, [("n", PropertyWaitBlock.NumberTypeId), ("l", PropertyWaitBlock.TokensTypeId), ("b", Probe)]);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var parked = await world.ParkedAsync(id);
        var activated = await world.HostOfAsync(id);
        var other = world.Cluster.Silos.First(silo => silo != activated);
        var host = world.WakingHost(other, authorization);
        var view = new WorkflowOwnerDeviceView(
            host.GetRequiredService<IServiceScopeFactory>(), NullLogger<WorkflowOwnerDeviceView>.Instance);
        var waker = host.GetRequiredService<IWorkflowRunWaker>();
        var temperature = Report(PropertyWaitBlock.Temperature, new(CapabilityKind.Number, Number: 21.5));

        WaitingRun[] Waiting(string property, MachineRunRow row) => [new(id, property, row.WaitSequence, row.OwnerUserId)];

        (await waker.ReportAsync(
            PropertyWaitBlock.Device, temperature, Waiting(PropertyWaitBlock.Temperature, parked), view, CancellationToken.None))
            .Should().Be(0);
        (await world.RowAsync(id)).WaitSequence.Should().Be(parked.WaitSequence);
        allowed = true;
        (await waker.ReportAsync(
            PropertyWaitBlock.Device, temperature, Waiting(PropertyWaitBlock.Temperature, parked), view, CancellationToken.None))
            .Should().Be(1);
        var second = await world.UntilAsync(
            id,
            row => row.State == MachineRunState.Parked && row.WaitSequence > parked.WaitSequence,
            "the number did not wake the run");

        var rooms = Report(PropertyWaitBlock.Rooms, new(CapabilityKind.TokenSet) { Tokens = ["kitchen", "hall"] });
        (await waker.ReportAsync(
            PropertyWaitBlock.Device, rooms, Waiting(PropertyWaitBlock.Rooms, second), view, CancellationToken.None))
            .Should().Be(1);

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.Resumed.Should().SatisfyRespectively(
            number => number.Should().Contain("\"value\":21.5"),
            list => list.Should().Contain("\"value\":[\"kitchen\",\"hall\"]"));
    }

    [Fact]
    public async Task A_fire_to_a_run_whose_activation_fails_is_repeated_until_the_block_is_back()
    {
        var id = await ParkAsync([("w", Wait), ("l", Late)], new WorkflowRunWorldSettings { StoredPrograms = true });
        await world.DeactivateAsync(world.Cluster.Silos[0], id);
        world.RemoveLateBlock();

        await FireAsync(Waker(0), "once");
        await MissedAsync(id, 2);
        (await world.RowAsync(id)).State.Should().Be(MachineRunState.Parked);
        world.RestoreLateBlock();

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.CountOf("l").Should().Be(1);
    }

    [Fact]
    public async Task A_delivery_handed_back_to_an_activation_that_fails_is_not_lost()
    {
        var id = await ParkAsync([("w", Wait), ("l", Late)], new WorkflowRunWorldSettings { StoredPrograms = true });
        var parked = await world.RowAsync(id);
        world.RemoveLateBlock();
        world.AnnounceStopOfAll();

        await world.Grain(world.Cluster.Silos[0], id).Deliver(
            new WorkflowRunDelivery(Trigger.ToString("D"), parked.WaitSequence, null, null));
        await MissedAsync(id, 2);
        (await world.RowAsync(id)).State.Should().Be(MachineRunState.Parked);
        world.RestoreLateBlock();
        world.TakeBackStopOfAll();

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.CountOf("l").Should().Be(1);
    }

    [Fact]
    public async Task A_wait_template_built_on_the_system_clock_times_out_by_the_workflow_clock()
    {
        world = await WorkflowRunWorld.StartAsync(
            2, [("t", "WaitTemplate"), ("b", Probe)], new WorkflowRunWorldSettings { Traced = true });
        world.Clock.Advance(TimeSpan.FromDays(30));
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await world.ParkedAsync(id);

        await RemindAsync(id, WorkflowRunSchedule.BackstopReminder);
        (await world.RowAsync(id)).State.Should().Be(MachineRunState.Parked);
        world.Clock.Advance(TimeSpan.FromHours(2));
        await world.Grain(world.Cluster.Silos[0], id).AsReference<IRemindable>()
            .ReceiveReminder(WorkflowRunSchedule.BackstopReminder, default);

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.StepOutputsAsync(id, "t")).Should().Contain("timed_out");
    }

    [Fact]
    public async Task A_duration_sleep_does_not_end_on_an_early_wake_and_ends_after_its_duration_on_the_workflow_clock()
    {
        world = await WorkflowRunWorld.StartAsync(
            2, [("s", WorkflowRunWorld.SleepBlockTypeId), ("b", Probe)], new WorkflowRunWorldSettings { Traced = true });
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await world.ParkedAsync(id);

        await RemindAsync(id, WorkflowRunSchedule.WakeReminder);
        await RemindAsync(id, WorkflowRunSchedule.BackstopReminder);
        await world.DeactivateAsync(world.Cluster.Silos[0], id);
        world.Clock.Advance(WorkflowRunWorld.SleepDuration - TimeSpan.FromMinutes(1));
        await RemindAsync(id, WorkflowRunSchedule.BackstopReminder);
        (await world.RowAsync(id)).State.Should().Be(MachineRunState.Parked);
        world.Board.CountOf("b").Should().Be(0);
        world.Clock.Advance(TimeSpan.FromMinutes(1));
        await world.Grain(world.Cluster.Silos[0], id).AsReference<IRemindable>()
            .ReceiveReminder(WorkflowRunSchedule.BackstopReminder, default);

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        (await world.StepNodesAsync(id)).Should().Equal("s", "b");
    }

    private async Task<Guid> ParkAsync((string, string)[] nodes, WorkflowRunWorldSettings? settings = null)
    {
        world = await WorkflowRunWorld.StartAsync(2, nodes, settings);
        world.Waits.Trigger("w", [Trigger.ToString("D")]);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        await world.ParkedAsync(id);
        return id;
    }

    private IWorkflowRunWaker Waker(int silo) =>
        world.WakingHost(world.Cluster.Silos[silo]).GetRequiredService<IWorkflowRunWaker>();

    private static Task<IReadOnlyList<Guid>> FireAsync(IWorkflowRunWaker waker, string marker) =>
        waker.FireAsync(
            Trigger,
            () => new Dictionary<string, object?> { ["data"] = marker },
            _ => Task.FromResult(true),
            CancellationToken.None);

    private static Dictionary<string, CanonicalCapabilityStateValue?> Report(string key, CanonicalCapabilityStateValue value) =>
        new(StringComparer.Ordinal) { [key] = value };

    private async Task RemindAsync(Guid id, string reminder)
    {
        var before = world.Trace.StepsOf(id);
        await world.Grain(world.Cluster.Silos[0], id).AsReference<IRemindable>().ReceiveReminder(reminder, default);
        await Spin.UntilAsync(
            () => Task.FromResult(world.Trace.StepsOf(id) > before), WorkflowRunWorld.Generous, "the reminder stepped nothing");
    }

    private async Task MissedAsync(Guid id, int times)
    {
        var from = FailedActivationsOf(id);
        await Spin.UntilAsync(
            () => Task.FromResult(FailedActivationsOf(id) >= from + times),
            WorkflowRunWorld.Generous,
            "the activation did not fail again");
    }

    private int FailedActivationsOf(Guid id) => world.Logs.Entries.Count(entry =>
        entry.Event.Name == "LogErrorActivatingGrain" && entry.Message.Contains($"workflowrun/{id:N}", StringComparison.Ordinal));
}
