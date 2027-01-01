using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Waking;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunWaitAttachmentsTests
{
    private const string Property = "light.brightness";

    private static readonly DateTimeOffset At = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly JsonSerializerOptions StateOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Guid executionId = Guid.NewGuid();
    private readonly Guid device = Guid.NewGuid();
    private readonly Guid active = Guid.NewGuid();
    private readonly Guid other = Guid.NewGuid();
    private readonly Guid owner = Guid.NewGuid();
    private readonly FakeLiveDeviceStates states = new();
    private readonly HidingOwnerDeviceView ownerDeviceView = new();
    private readonly RecordingLogger<DevicePropertyWaits> logger = new();
    private readonly List<MachineRunDelivery> delivered = [];
    private readonly IMachineRunStore inner = Substitute.For<IMachineRunStore>();
    private readonly FakeLiveHelperValues helpers = new(Substitute.For<IServiceScopeFactory>());
    private readonly RecordingLogger<HelperValueWaits> helperLogger = new();
    private readonly Guid first = Guid.NewGuid();
    private readonly Guid second = Guid.NewGuid();
    private readonly WorkflowRunWaitAttachments wait;

    public WorkflowRunWaitAttachmentsTests()
    {
        var source = new DeviceSourceFacts(active, Guid.NewGuid(), "active", "Light", SourceHealth.Online, 0, null);
        var view = new DeviceIngestView
        {
            Id = device,
            DeviceType = "Light",
            RetiredAtUtc = null,
            FreshnessTtlSecondsOverride = null,
            Sources = [source, new DeviceSourceFacts(other, Guid.NewGuid(), "other", "Light", SourceHealth.Online, 1, null)],
            ActiveSource = source,
            OutboundActiveDescriptor = null,
        };
        var views = new DeviceIngestViewCache(
            (_, _) => Task.FromResult<DeviceIngestView?>(view),
            Substitute.For<ISystemClock>(),
            new FakeClusterBus(),
            new DeviceIngestViewPending(),
            new FakeDeviceView());
        wait = new WorkflowRunWaitAttachments(
            executionId,
            new WorkflowRunWaitSources(
                new DevicePropertyWaits(states, views, ownerDeviceView, logger), new HelperValueWaits(helpers, helperLogger)),
            delivered.Add);
    }

    private string Key => PropertyWaitKey.Of(device, Property);

    [Fact]
    public async Task An_attach_that_fails_leaves_the_commit_as_it_was_and_warns()
    {
        states.Failure = new TimeoutException("the grain did not answer");
        var committed = new MachineRunCommitResult.Committed(Row(MachineRunState.Parked, 4), false);
        inner.CommitAsync(Arg.Any<MachineRunCommit>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MachineRunCommitResult>(committed));
        var store = new WorkflowRunStore(inner, new WorkflowRunHttpCalls(executionId), wait, new WorkflowRunMemory());

        var result = await store.CommitAsync(new MachineRunCommit(executionId, 1, [], Parked(), null, At));

        result.Should().BeSameAs(committed);
        delivered.Should().BeEmpty();
        logger.Warnings.Should().ContainSingle().Which.Should().Contain(executionId.ToString());
    }

    [Fact]
    public async Task A_park_delivers_the_value_the_active_source_holds()
    {
        states.Hold(device, Held(other, 10), Held(active, 70));

        await ParkAsync(4);

        var delivery = delivered.Should().ContainSingle().Subject;
        (delivery.Key, delivery.WaitSequence).Should().Be((Key, 4L));
        delivery.Variables!["value"].Should().Be(70d);
        states.Attached.Should().ContainSingle().Which.Should().Be((device, new WaitingRun(executionId, Property, 4, owner)));
    }

    [Fact]
    public async Task A_park_whose_owner_may_not_view_the_device_attaches_without_a_value()
    {
        states.Hold(device, Held(active, 70));
        ownerDeviceView.LoseView(owner);

        await ParkAsync(4);

        delivered.Should().BeEmpty();
        states.Attached.Should().ContainSingle().Which.Should().Be((device, new WaitingRun(executionId, Property, 4, owner)));
    }

    [Fact]
    public async Task Leaving_a_park_detaches_exactly_the_attached_sequence()
    {
        await ParkAsync(4);

        await CommittedAsync(new MachineRunTarget.Running(), Row(MachineRunState.Running, 4));
        await CommittedAsync(new MachineRunTarget.Running(), Row(MachineRunState.Running, 4));

        states.Detached.Should().Equal((device, executionId, 4L));
    }

    [Fact]
    public void A_delivery_detaches_a_wait_that_is_over_and_no_current_or_newer_one()
    {
        wait.Read(Row(MachineRunState.Parked, 5));

        wait.Delivered(Key, 5);
        wait.Delivered(Key, 6);
        states.Detached.Should().BeEmpty();
        wait.Delivered(Key, 4);

        states.Detached.Should().Equal((device, executionId, 4L));
    }

    [Fact]
    public void A_delivery_to_a_finished_or_missing_run_detaches()
    {
        wait.Read(Row(MachineRunState.Finished, 5));
        wait.Delivered(Key, 5);
        wait.Read(null);
        wait.Delivered(Key, 1);

        states.Detached.Should().Equal((device, executionId, 5L), (device, executionId, 1L));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(MachineRunState.Finished, 4)]
    [InlineData(MachineRunState.Running, 4)]
    [InlineData(MachineRunState.Parked, 5)]
    public async Task A_commit_lost_to_another_writer_that_ended_the_wait_detaches_it_once(MachineRunState? state, long sequence)
    {
        await ParkAsync(4);
        var current = state is { } reached ? Row(reached, sequence) : null;

        await LostToAsync(current);
        await LostToAsync(current);

        states.Detached.Should().Equal((device, executionId, 4L));
    }

    [Fact]
    public async Task A_commit_lost_to_another_writer_that_left_the_wait_open_keeps_it_attached()
    {
        await ParkAsync(4);

        await LostToAsync(Row(MachineRunState.Parked, 4));

        states.Detached.Should().BeEmpty();
    }

    [Fact]
    public async Task A_delivery_whose_run_turns_out_to_be_gone_detaches_a_wait_an_earlier_activation_attached()
    {
        wait.Read(Row(MachineRunState.Parked, 4));
        wait.Delivered(Key, 4);

        await LostToAsync(null);

        states.Detached.Should().Equal((device, executionId, 4L));
    }

    [Fact]
    public async Task A_park_on_several_helpers_attaches_all_and_then_delivers_one_check_without_variables_or_data()
    {
        await ParkOnHelpersAsync(4);

        helpers.Attached.Should().BeEquivalentTo([(first, executionId, 4L), (second, executionId, 4L)]);
        var delivery = delivered.Should().ContainSingle().Subject;
        (delivery.Key, delivery.WaitSequence, delivery.Data, delivery.Variables)
            .Should().Be((HelperWaitKey.Of(first), 4L, null, null));
    }

    [Fact]
    public async Task A_park_committed_again_at_the_same_wait_attaches_and_checks_nothing_more()
    {
        await ParkOnHelpersAsync(4);

        await ParkOnHelpersAsync(4);

        helpers.Attached.Should().HaveCount(2);
        delivered.Should().ContainSingle();
        helpers.Detached.Should().BeEmpty();
    }

    [Fact]
    public async Task A_park_at_the_next_wait_detaches_the_earlier_one_and_attaches_again()
    {
        await ParkOnHelpersAsync(4);

        await ParkOnHelpersAsync(5);

        helpers.Detached.Should().BeEquivalentTo([(first, executionId, 4L), (second, executionId, 4L)]);
        helpers.Attached.Should().HaveCount(4);
        delivered.Select(delivery => delivery.WaitSequence).Should().Equal(4L, 5L);
    }

    [Fact]
    public async Task Leaving_a_park_detaches_every_helper_once()
    {
        await ParkOnHelpersAsync(4);

        await CommittedAsync(new MachineRunTarget.Running(), Row(MachineRunState.Running, 4));
        await CommittedAsync(new MachineRunTarget.Running(), Row(MachineRunState.Running, 4));

        helpers.Detached.Should().BeEquivalentTo([(first, executionId, 4L), (second, executionId, 4L)]);
    }

    [Fact]
    public async Task A_late_delivery_of_a_wait_that_is_over_detaches_that_one_helper()
    {
        await ParkOnHelpersAsync(5);

        wait.Delivered(HelperWaitKey.Of(second), 4);

        helpers.Detached.Should().Equal((second, executionId, 4L));
    }

    [Fact]
    public async Task A_helper_that_cannot_be_attached_is_warned_about_and_the_run_still_checks()
    {
        helpers.Failure = new TimeoutException("the grain did not answer");

        await ParkOnHelpersAsync(4);

        delivered.Should().ContainSingle();
        helperLogger.Warnings.Should().HaveCount(2).And.OnlyContain(warning => warning.Contains(executionId.ToString()));
    }

    private Task ParkOnHelpersAsync(long sequence) => CommittedAsync(
        new MachineRunTarget.Parked(MachineRunParkedKind.Trigger, [HelperWaitKey.Of(first), HelperWaitKey.Of(second)]),
        Row(MachineRunState.Parked, sequence));

    private Task LostToAsync(MachineRunRow? current) => wait.CommittedAsync(
        new MachineRunTarget.Running(),
        current is null ? new MachineRunCommitResult.Missing() : new MachineRunCommitResult.Conflict(current));

    private Task ParkAsync(long sequence) => CommittedAsync(Parked(), Row(MachineRunState.Parked, sequence));

    private Task CommittedAsync(MachineRunTarget target, MachineRunRow row) =>
        wait.CommittedAsync(target, new MachineRunCommitResult.Committed(row, false));

    private MachineRunTarget Parked() =>
        new MachineRunTarget.Parked(MachineRunParkedKind.Trigger, [PropertyWaitKey.OfDevice(device), Key]);

    private MachineRunRow Row(MachineRunState state, long sequence) => new(
        executionId, Guid.NewGuid(), state, null, null, 1, sequence, 1, owner, null, WorkflowStartKind.Manual,
        WorkflowTraceMode.Full, true, At, At, null);

    private static HeldSourceState Held(Guid sourceId, int brightness) => new(
        sourceId,
        null,
        JsonSerializer.Serialize(
            new LightDevice(Guid.NewGuid(), "ext", "Lamp", Online: true, LastUpdateUtc: At, IsOn: true, Brightness: brightness),
            typeof(LightDevice),
            StateOptions),
        At,
        null,
        1);
}
