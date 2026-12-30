using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Waking;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class DeviceGrainWaitingRunTests : IAsyncLifetime
{
    private const string Property = PropertyWaitBlock.Brightness;
    private const string Member = "outlet.channels[2].isOn";
    private const string Undeclared = "outlet.channels[5].isOn";

    private static readonly Guid Device = PropertyWaitBlock.Device;

    private readonly Detaches detaches = new();
    private WorkflowRunWorld world = null!;
    private Guid source;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (world is not null)
        {
            await world.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_reset_device_grain_rebuilds_the_waits_of_declared_properties_and_warns_about_the_others()
    {
        await StartAsync(1, [("w", WaitBlock.DefaultTypeId)]);
        var onProperty = await ParkOnAsync(Property);
        var onMember = await ParkOnAsync(Member);
        var onUndeclared = await ParkOnAsync(Undeclared);
        await Grain().ResetAsync();

        var waiting = await ReportAsync(null, Property, Member, Undeclared);

        waiting.Should().BeEquivalentTo(
        [
            new WaitingRun(onProperty.ExecutionId, Property, onProperty.WaitSequence, WorkflowRunWorld.Owner),
            new WaitingRun(onMember.ExecutionId, Member, onMember.WaitSequence, WorkflowRunWorld.Owner),
        ]);
        world.Logs.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(onUndeclared.ExecutionId.ToString(), StringComparison.Ordinal)
            && entry.Message.Contains(Device.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_report_finishes_a_run_that_waited_through_a_restart_of_every_silo()
    {
        await StartAsync(1, [("w", WaitBlock.DefaultTypeId), ("b", ProbeLeafBlock.TypeId)]);
        var parked = await ParkOnAsync(Property);
        foreach (var silo in world.Cluster.Silos)
        {
            await world.Cluster.StopAsync(silo);
        }

        await world.Cluster.AddSiloAsync();
        var waiting = await ReportAsync(70, Property);
        await WakeAsync(70, waiting);

        (await world.FinishedAsync(parked.ExecutionId)).Outcome.Should().Be(MachineRunOutcome.Completed);
    }

    [Fact]
    public async Task A_run_that_waits_again_on_the_property_is_woken_again_and_a_late_delivery_leaves_it_attached()
    {
        await StartAsync(1, [("a", PropertyWaitBlock.BrightnessTypeId), ("b", PropertyWaitBlock.BrightnessTypeId), ("c", ProbeLeafBlock.TypeId)]);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var first = await world.ParkedAsync(id);
        await AttachedAsync(id, first.WaitSequence);

        var waiting = await ReportAsync(30, Property);
        await ReportAsync(null, Property);
        await WakeAsync(30, waiting);
        var second = await world.UntilAsync(
            id,
            row => row.State == MachineRunState.Parked && row.WaitSequence > first.WaitSequence,
            "the run did not wait a second time");
        await AttachedAsync(id, second.WaitSequence);
        var detached = detaches.CountOf(id, first.WaitSequence);
        await world.Grain(world.Cluster.Silos[0], id).Deliver(new WorkflowRunDelivery(
            PropertyWaitKey.Of(Device, Property), first.WaitSequence, null, PropertyWakes.Variables(30d)));
        await detaches.ReachedAsync(id, first.WaitSequence, detached + 1);

        var again = await ReportAsync(40, Property);
        again.Should().ContainSingle().Which.WaitSequence.Should().Be(second.WaitSequence);
        await WakeAsync(40, again);

        (await world.FinishedAsync(id)).Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.Resumed.Should().SatisfyRespectively(
            value => value.Should().Contain("\"value\":30"),
            value => value.Should().Contain("\"value\":40"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_that_ended_while_its_grain_was_gone_is_answered_once_more_and_then_no_longer(bool rowDeleted)
    {
        await StartAsync(1, [("w", WaitBlock.DefaultTypeId)]);
        var parked = await ParkOnAsync(Property);
        var id = parked.ExecutionId;
        if (rowDeleted)
        {
            await world.DeleteRunAsync(id);
            await world.DeactivateAsync(world.Cluster.Silos[0], id);
        }
        else
        {
            await world.DeactivateAsync(world.Cluster.Silos[0], id);
            await world.Grain(world.Cluster.Silos[0], id).Cancel();
            await world.FinishedAsync(id);
        }

        var stale = await ReportAsync(70, Property);
        stale.Should().ContainSingle().Which.ExecutionId.Should().Be(id);
        await WakeAsync(70, stale);
        await detaches.ReachedAsync(id, parked.WaitSequence, 1);

        (await ReportAsync(80, Property)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_whose_row_vanished_under_its_live_grain_is_answered_once_more_and_then_no_longer(bool activatedAgain)
    {
        await StartAsync(1, [("w", WaitBlock.DefaultTypeId)]);
        var parked = await ParkOnAsync(Property);
        var id = parked.ExecutionId;
        if (activatedAgain)
        {
            await world.DeactivateAsync(world.Cluster.Silos[0], id);
            await world.Grain(world.Cluster.Silos[0], id).Run();
        }

        await world.DeleteRunAsync(id);

        var stale = await ReportAsync(70, Property);
        stale.Should().ContainSingle().Which.ExecutionId.Should().Be(id);
        await WakeAsync(70, stale);
        await detaches.ReachedAsync(id, parked.WaitSequence, 1);

        (await ReportAsync(80, Property)).Should().BeEmpty();
    }

    private async Task StartAsync(int silos, (string, string)[] nodes)
    {
        world = await WorkflowRunWorld.StartAsync(0, nodes, new WorkflowRunWorldSettings
        {
            Services = services => DeviceRows.AddDeviceWaits(
                services, world.Cluster.ConnectionString, inner => new ObservedStates(inner, detaches)),
        });
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Light,
        [
            new CapabilityAvailability(Property, CapabilityKind.Number, true, "Brightness"),
            new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(2, "two", "Two")],
            },
        ]);
        source = (await DeviceRows.AddDeviceAsync(
            world.Cluster.ConnectionString, Device, new StoredState(DescriptorJson: LiveDeviceWorld.Json(descriptor))))[0];
        for (var index = 0; index < silos; index++)
        {
            await world.Cluster.AddSiloAsync();
        }
    }

    private IDeviceGrain Grain() => world.Cluster.Silos[0].Grains.GetGrain<IDeviceGrain>(Device);

    private async Task<MachineRunRow> ParkOnAsync(string property)
    {
        world.Waits.Trigger("w", [PropertyWaitKey.OfDevice(Device), PropertyWaitKey.Of(Device, property)]);
        var id = await world.AdmitAsync();
        await world.Grain(world.Cluster.Silos[0], id).Run();
        var parked = await world.ParkedAsync(id);
        await AttachedAsync(id, parked.WaitSequence);
        return parked;
    }

    private Task AttachedAsync(Guid id, long sequence) => Spin.UntilAsync(
        async () => (await Grain().ReadAsync([])).WaitingRuns.Any(run => run.ExecutionId == id && run.WaitSequence == sequence),
        WorkflowRunWorld.Generous,
        "the run did not attach");

    private async Task<WaitingRun[]> ReportAsync(int? brightness, params string[] properties)
    {
        var answers = await Grain().ReportAsync(
        [
            new DeviceReport(
                source, null, LiveDeviceWorld.Json(TestLamps.Light(brightness: brightness)), DeviceRows.Start, null, properties),
        ]);
        return answers.Should().ContainSingle().Which.Should().BeOfType<DeviceReportAnswer.Accepted>().Subject.WaitingRuns;
    }

    private async Task WakeAsync(double brightness, IReadOnlyList<WaitingRun> waiting)
    {
        var waker = world.WakingHost(world.Cluster.Silos[0]).GetRequiredService<IWorkflowRunWaker>();
        var state = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.Ordinal)
        {
            [Property] = new(CapabilityKind.Number, Number: brightness),
        };

        (await waker.ReportAsync(Device, state, waiting, TestMatchGate.EveryDeviceVisible, CancellationToken.None))
            .Should().Be(waiting.Count);
    }

    private sealed class Detaches
    {
        private readonly ConcurrentQueue<(Guid, long)> done = new();

        public void Done(Guid executionId, long waitSequence) => done.Enqueue((executionId, waitSequence));

        public int CountOf(Guid executionId, long waitSequence) => done.Count(entry => entry == (executionId, waitSequence));

        public Task ReachedAsync(Guid executionId, long waitSequence, int times) => Spin.UntilAsync(
            () => Task.FromResult(CountOf(executionId, waitSequence) >= times),
            WorkflowRunWorld.Generous,
            "the wait was not detached");
    }

    private sealed class ObservedStates(ILiveDeviceStates inner, Detaches detaches) : ILiveDeviceStates
    {
        public Task<IReadOnlyDictionary<Guid, DeviceReading>> ReadAsync(
            IReadOnlyCollection<AskedDevice> devices, CancellationToken cancellationToken) =>
            inner.ReadAsync(devices, cancellationToken);

        public Task<IReadOnlyList<DeviceReportAnswer>> ReportAsync(
            Guid logicalDeviceId, IReadOnlyList<DeviceReport> reports, CancellationToken cancellationToken) =>
            inner.ReportAsync(logicalDeviceId, reports, cancellationToken);

        public UnwrittenDeviceStates Unwritten() => inner.Unwritten();

        public Task AcceptedAsync(Guid logicalDeviceId, AcceptedDeviceCommand command) =>
            inner.AcceptedAsync(logicalDeviceId, command);

        public Task FinishedAsync(Guid logicalDeviceId, FinishedDeviceCommand command) =>
            inner.FinishedAsync(logicalDeviceId, command);

        public Task<IReadOnlyList<HeldSourceState>> AttachAsync(Guid logicalDeviceId, WaitingRun run) =>
            inner.AttachAsync(logicalDeviceId, run);

        public async Task DetachAsync(Guid logicalDeviceId, Guid executionId, long waitSequence)
        {
            await inner.DetachAsync(logicalDeviceId, executionId, waitSequence);
            detaches.Done(executionId, waitSequence);
        }

        public Task ResetAsync(IReadOnlyCollection<Guid> logicalDeviceIds) => inner.ResetAsync(logicalDeviceIds);
    }
}
