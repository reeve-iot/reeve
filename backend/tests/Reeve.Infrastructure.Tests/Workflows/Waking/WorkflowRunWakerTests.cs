using AwesomeAssertions;
using NSubstitute;
using Orleans;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Tests.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Waking;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Waking;

public sealed class WorkflowRunWakerTests : IDisposable
{
    private static readonly Guid Device = Guid.Parse("6F1C2D3E-4A5B-4C6D-8E9F-0A1B2C3D4E5F");
    private static readonly Guid Trigger = Guid.Parse("0B1C2D3E-4A5B-4C6D-8E9F-0A1B2C3D4E5F");
    private const string Property = "thermostat.currentTemperature";

    private readonly IMachineRunStore store = Substitute.For<IMachineRunStore>();
    private readonly List<string[]> lookups = [];
    private readonly List<(Guid Run, WorkflowRunDelivery Delivery)> delivered = [];
    private readonly List<MachineRunWaiter> waiters = [];
    private readonly WorkflowRunCalls calls;
    private readonly WorkflowRunWaker waker;
    private Task deliveryAnswer = Task.CompletedTask;

    public WorkflowRunWakerTests()
    {
        calls = TestRunCalls.Create(new ArmedTimeProvider(), new RecordingLogger<WorkflowRunCalls>());
        store.FindWaitersAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var keys = call.Arg<IReadOnlyCollection<string>>().ToArray();
            lookups.Add(keys);
            return Task.FromResult<IReadOnlyList<MachineRunWaiter>>([.. waiters.Where(waiter => keys.Contains(waiter.Key))]);
        });
        var grains = Substitute.For<IGrainFactory>();
        grains.GetGrain<IWorkflowRunGrain>(Arg.Any<Guid>(), Arg.Any<string?>()).Returns(call =>
        {
            var id = call.Arg<Guid>();
            var grain = Substitute.For<IWorkflowRunGrain>();
            grain.Deliver(Arg.Any<WorkflowRunDelivery>()).Returns(sent =>
            {
                delivered.Add((id, sent.Arg<WorkflowRunDelivery>()));
                return deliveryAnswer;
            });
            return grain;
        });
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.Returns(grains);
        waker = new WorkflowRunWaker(store, cluster, calls, new RecordingLogger<WorkflowRunWaker>());
    }

    public void Dispose() => calls.Dispose();

    [Fact]
    public async Task A_fire_looks_up_the_bare_trigger_id_and_hands_each_waiter_its_own_sequence_and_the_payload_once()
    {
        var first = Waiting(Trigger.ToString("D"), 2);
        var second = Waiting(Trigger.ToString("D"), 7);
        var gated = 0;
        var built = 0;

        var woken = await waker.FireAsync(
            Trigger,
            () =>
            {
                built++;
                return new Dictionary<string, object?> { ["triggerData"] = "x" };
            },
            _ =>
            {
                gated++;
                return Task.FromResult(true);
            },
            CancellationToken.None);

        lookups.Should().ContainSingle().Which.Should().Equal(Trigger.ToString("D"));
        woken.Should().Equal(first.ExecutionId, second.ExecutionId);
        gated.Should().Be(1);
        built.Should().Be(1);
        delivered.Select(sent => (sent.Run, sent.Delivery.Key, sent.Delivery.WaitSequence)).Should().Equal(
            (first.ExecutionId, first.Key, 2L), (second.ExecutionId, second.Key, 7L));
        delivered.Select(sent => sent.Delivery.DataJson).Should().AllBe("""{"triggerData":"x"}""");
        delivered.Select(sent => sent.Delivery.Variables).Should().AllSatisfy(variables => variables.Should().BeNull());
    }

    [Fact]
    public async Task A_fire_nobody_waits_for_asks_neither_the_gate_nor_the_payload()
    {
        var woken = await waker.FireAsync(
            Trigger,
            () => throw new InvalidOperationException("the payload was built"),
            _ => throw new InvalidOperationException("the gate was asked"),
            CancellationToken.None);

        woken.Should().BeEmpty();
        delivered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refusing_gate_delivers_nothing_and_builds_no_payload()
    {
        Waiting(Trigger.ToString("D"), 1);

        var woken = await waker.FireAsync(
            Trigger,
            () => throw new InvalidOperationException("the payload was built"),
            _ => Task.FromResult(false),
            CancellationToken.None);

        woken.Should().BeEmpty();
        delivered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_fire_answers_before_a_delivery_that_hangs_is_taken()
    {
        var waiter = Waiting(Trigger.ToString("D"), 1);
        var held = new TaskCompletionSource();
        deliveryAnswer = held.Task;

        var fired = waker.FireAsync(Trigger, () => null, _ => Task.FromResult(true), CancellationToken.None);

        fired.IsCompletedSuccessfully.Should().BeTrue();
        (await fired).Should().Equal(waiter.ExecutionId);
        delivered.Should().ContainSingle().Which.Delivery.DataJson.Should().BeNull();
        held.SetResult();
    }

    [Fact]
    public async Task A_report_wakes_the_waiting_runs_whose_property_it_holds_without_a_store_call()
    {
        var waiter = Parked(Property, 4);
        var silent = Parked("thermostat.humidity", 2);
        var report = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.Ordinal)
        {
            [Property] = new(CapabilityKind.Number, Number: 21.5),
            ["thermostat.mode"] = new(CapabilityKind.Enum, Text: "heat"),
            ["thermostat.humidity"] = null,
        };

        var published = await waker.ReportAsync(
            Device, report, [waiter, silent], TestMatchGate.EveryDeviceVisible, CancellationToken.None);

        published.Should().Be(1);
        store.ReceivedCalls().Should().BeEmpty();
        var sent = delivered.Should().ContainSingle().Subject;
        (sent.Run, sent.Delivery.Key, sent.Delivery.WaitSequence, sent.Delivery.DataJson)
            .Should().Be((waiter.ExecutionId, $"{Device:D}/{Property}", 4L, (string?)null));
    }

    public static TheoryData<string, CanonicalCapabilityStateValue, object> ValuesByKind() => new()
    {
        { "light.isOn", new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true), true },
        { Property, new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 21.5), 21.5d },
        { "thermostat.mode", new CanonicalCapabilityStateValue(CapabilityKind.Enum, Text: "heat"), "heat" },
        { "media.title", new CanonicalCapabilityStateValue(CapabilityKind.Text, Text: "News"), "News" },
        { "media.source", new CanonicalCapabilityStateValue(CapabilityKind.OpenEnum, Text: "hdmi1"), "hdmi1" },
        {
            "vacuum.rooms",
            new CanonicalCapabilityStateValue(CapabilityKind.TokenSet) { Tokens = ["kitchen", "hall"] },
            new List<string> { "kitchen", "hall" }
        },
    };

    [Theory]
    [MemberData(nameof(ValuesByKind))]
    public async Task A_held_value_is_delivered_as_the_variable_value_in_its_kinds_CLR_type(
        string key, CanonicalCapabilityStateValue held, object expected)
    {
        await waker.ReportAsync(
            Device, Report(key, held), [Parked(key, 1)], TestMatchGate.EveryDeviceVisible, CancellationToken.None);

        var variables = delivered.Should().ContainSingle().Which.Delivery.Variables;
        variables.Should().NotBeNull();
        variables!.Keys.Should().Equal("value");
        variables["value"].Should().BeOfType(expected.GetType()).And.BeEquivalentTo(expected);
    }

    public static TheoryData<string, CanonicalCapabilityStateValue?> NoValue() => new()
    {
        { "null", null },
        { "toggle without a value", new CanonicalCapabilityStateValue(CapabilityKind.Toggle) },
        { "NaN", new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: double.NaN) },
        { "positive infinity", new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: double.PositiveInfinity) },
        { "negative infinity", new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: double.NegativeInfinity) },
    };

    [Theory]
    [MemberData(nameof(NoValue))]
    public async Task A_report_without_a_usable_value_wakes_nobody(string why, CanonicalCapabilityStateValue? held)
    {
        var published = await waker.ReportAsync(
            Device, Report(Property, held), [Parked(Property, 1)], TestMatchGate.EveryDeviceVisible, CancellationToken.None);

        published.Should().Be(0, why);
        store.ReceivedCalls().Should().BeEmpty(why);
        delivered.Should().BeEmpty(why);
    }

    [Fact]
    public async Task A_report_wakes_only_the_runs_whose_workflow_owner_may_view_the_device()
    {
        var lostView = Parked(Property, 1);
        var stillViewing = Parked(Property, 1);
        var owners = new HidingOwnerDeviceView();
        owners.LoseView(lostView.OwnerId);

        var published = await waker.ReportAsync(
            Device, Report(Property, new(CapabilityKind.Number, Number: 22)), [lostView, stillViewing], owners,
            CancellationToken.None);

        published.Should().Be(1);
        delivered.Should().ContainSingle().Which.Run.Should().Be(stillViewing.ExecutionId);
    }

    [Fact]
    public async Task A_report_nobody_waits_for_does_not_ask_the_owner_view()
    {
        var owners = Substitute.For<IWorkflowOwnerDeviceView>();

        var published = await waker.ReportAsync(
            Device, Report(Property, new(CapabilityKind.Number, Number: 22)), [], owners, CancellationToken.None);

        published.Should().Be(0);
        owners.ReceivedCalls().Should().BeEmpty();
    }

    private static WaitingRun Parked(string property, long sequence) => new(Guid.NewGuid(), property, sequence, Guid.NewGuid());

    private static Dictionary<string, CanonicalCapabilityStateValue?> Report(string key, CanonicalCapabilityStateValue? value) =>
        new(StringComparer.Ordinal) { [key] = value };

    private MachineRunWaiter Waiting(string key, long sequence)
    {
        var waiter = new MachineRunWaiter(Guid.NewGuid(), Guid.NewGuid(), key, sequence);
        waiters.Add(waiter);
        return waiter;
    }
}
