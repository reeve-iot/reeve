using AwesomeAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using Reeve.PluginAbstractions.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls;

public sealed class PluginHolderCallForwardTests
{
    private const string PluginType = "midea-ac";
    private const string Resource = "192.168.1.20";
    private static readonly Guid Instance = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly DeviceCommand Command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Number("light.brightness", 40));

    private static Task ForwardAsync(HolderCallRig rig, PluginHolderCall? call = null) =>
        rig.Calls.ForwardAsync(PluginType, Instance, Resource, call ?? PluginHolderCall.Typed("dev-1", Command), CancellationToken.None);

    public static TheoryData<ReplicaRelayOutcome, Type?, object?> Outcomes() => new()
    {
        { new ReplicaRelayOutcome.Answered(PluginHolderCallWire.Ok), null, null },
        { new ReplicaRelayOutcome.Answered(PluginHolderCallWire.NotHolder), typeof(PluginHolderUnavailableException), PluginHolderUnavailableReason.HolderMoved },
        { new ReplicaRelayOutcome.Answered(PluginHolderCallWire.Unreadable), typeof(PluginHolderUnavailableException), PluginHolderUnavailableReason.NotTaken },
        { new ReplicaRelayOutcome.Answered(PluginHolderCallWire.Failed("timeout")), typeof(PluginHolderCallFailedException), "timeout" },
        { new ReplicaRelayOutcome.Answered(PluginHolderCallWire.Failed("a-code-a-newer-holder-added")), typeof(PluginHolderCallFailedException), "a-code-a-newer-holder-added" },
        { new ReplicaRelayOutcome.Answered("an-answer-this-build-does-not-know"), typeof(PluginHolderCallUnconfirmedException), null },
        { new ReplicaRelayOutcome.NotTaken(), typeof(PluginHolderUnavailableException), PluginHolderUnavailableReason.NotTaken },
        { new ReplicaRelayOutcome.TargetGone(), typeof(PluginHolderUnavailableException), PluginHolderUnavailableReason.NotTaken },
        { new ReplicaRelayOutcome.NoAnswer(), typeof(PluginHolderCallUnconfirmedException), null },
        { new ReplicaRelayOutcome.Failed(), typeof(PluginHolderCallUnconfirmedException), null },
    };

    [Theory]
    [MemberData(nameof(Outcomes))]
    public async Task A_relay_outcome_maps_to_ran_never_ran_or_may_have_run(ReplicaRelayOutcome outcome, Type? thrown, object? detail)
    {
        var rig = new HolderCallRig();
        rig.HolderIs("replica-b");
        rig.RelayAnswers(outcome);

        var failure = await Record.ExceptionAsync(() => ForwardAsync(rig));

        if (thrown is null)
        {
            failure.Should().BeNull();
            return;
        }

        failure.Should().BeOfType(thrown);
        switch (failure)
        {
            case PluginHolderUnavailableException unavailable:
                unavailable.Reason.Should().Be((PluginHolderUnavailableReason)detail!);
                unavailable.ResourceId.Should().Be(Resource);
                break;
            case PluginHolderCallFailedException failed:
                failed.ReasonCode.Should().Be((string)detail!);
                break;
            case PluginHolderCallUnconfirmedException unconfirmed:
                unconfirmed.ResourceId.Should().Be(Resource);
                break;
        }
    }

    [Fact]
    public async Task A_relay_that_throws_reports_that_the_call_may_have_run()
    {
        var rig = new HolderCallRig();
        rig.HolderIs("replica-b");
        rig.Relay.SendToReplicaAsync(default!, default!, default!, default, default, default)
            .ThrowsAsyncForAnyArgs(new InvalidOperationException("transport"));

        var failure = await Record.ExceptionAsync(() => ForwardAsync(rig));

        failure.Should().BeOfType<PluginHolderCallUnconfirmedException>();
    }

    [Fact]
    public async Task No_holder_fails_fast_as_never_ran_without_a_send()
    {
        var rig = new HolderCallRig();
        rig.HolderIs(null);

        var failure = await Record.ExceptionAsync(() => ForwardAsync(rig));

        failure.Should().BeOfType<PluginHolderUnavailableException>().Which.Reason.Should().Be(PluginHolderUnavailableReason.NoHolder);
        rig.Sends().Should().BeEmpty();
    }

    [Fact]
    public async Task A_holder_lookup_that_fails_is_never_ran_without_a_send()
    {
        var rig = new HolderCallRig();
        rig.Holders.FindHolderReplicaAsync(default!, default).ThrowsAsyncForAnyArgs(new TimeoutException());

        var failure = await Record.ExceptionAsync(() => ForwardAsync(rig));

        failure.Should().BeOfType<PluginHolderUnavailableException>().Which.Reason.Should().Be(PluginHolderUnavailableReason.NoHolder);
        rig.Sends().Should().BeEmpty();
    }

    [Fact]
    public async Task A_slot_held_by_this_replica_without_a_local_lease_is_a_moved_holder_and_is_not_sent_to_itself()
    {
        var rig = new HolderCallRig();
        rig.Run(PluginType, Instance);
        rig.HolderIs(rig.ReplicaId);

        var failure = await Record.ExceptionAsync(() => ForwardAsync(rig));

        failure.Should().BeOfType<PluginHolderUnavailableException>().Which.Reason.Should().Be(PluginHolderUnavailableReason.HolderMoved);
        rig.Sends().Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_that_holds_the_lease_runs_its_own_plugin_here_without_an_ask()
    {
        var rig = new HolderCallRig();
        var plugin = rig.Run(PluginType, Instance);
        rig.Hold(PluginType, Instance, Resource);

        await ForwardAsync(rig, PluginHolderCall.Raw("dev-1", "power", "{\"on\":true}"));

        await plugin.Received(1).SendDeviceCommandAsync("dev-1", "power", "{\"on\":true}", Arg.Any<CancellationToken>());
        rig.Sends().Should().BeEmpty();
        await rig.Holders.DidNotReceiveWithAnyArgs().FindHolderReplicaAsync(default!, default);
    }

    public static TheoryData<string> Verbs() => new() { PluginHolderCall.DeviceCommandVerb, PluginHolderCall.RawDeviceCommandVerb, PluginHolderCall.ResyncVerb };

    [Theory]
    [MemberData(nameof(Verbs))]
    public async Task A_forwarded_call_reaches_the_same_instance_on_the_holder_with_the_same_arguments(string verb)
    {
        var caller = new HolderCallRig("replica-a");
        var holder = new HolderCallRig("replica-b");
        var plugin = holder.Run(PluginType, Instance);
        holder.Hold(PluginType, Instance, Resource);
        caller.HolderIs(holder.ReplicaId);
        caller.RelayDeliversTo(holder);
        var command = new DeviceCommand(DeviceType.Light, [
            DeviceCommandValue.Toggle("light.on", true),
            DeviceCommandValue.Color("light.color", new ColorValue(10, 20, 30, Hue: 120, Saturation: 50)),
            DeviceCommandValue.TokenSet("vacuum.rooms", ["kitchen"]),
        ]);
        var call = verb switch
        {
            PluginHolderCall.DeviceCommandVerb => PluginHolderCall.Typed("dev-1", command),
            PluginHolderCall.RawDeviceCommandVerb => PluginHolderCall.Raw("dev-1", "power", "{\"on\":true}"),
            _ => PluginHolderCall.Resync(),
        };

        await ForwardAsync(caller, call);

        switch (verb)
        {
            case PluginHolderCall.DeviceCommandVerb:
                await plugin.Received(1).SendDeviceCommandAsync("dev-1",
                    Arg.Is<DeviceCommand>(c => c.DeviceType == command.DeviceType && c.Values.SequenceEqual(command.Values, ValueComparer.Instance)),
                    Arg.Any<CancellationToken>());
                break;
            case PluginHolderCall.RawDeviceCommandVerb:
                await plugin.Received(1).SendDeviceCommandAsync("dev-1", "power", "{\"on\":true}", Arg.Any<CancellationToken>());
                break;
            default:
                await plugin.Received(1).TriggerResyncAsync(Arg.Any<CancellationToken>());
                break;
        }
    }

    [Fact]
    public async Task A_forward_names_the_callers_own_plugin_instance_and_is_bounded_by_the_device_command_timeout()
    {
        var caller = new HolderCallRig("replica-a");
        caller.HolderIs("replica-b");
        caller.RelayAnswers(new ReplicaRelayOutcome.Answered(PluginHolderCallWire.Ok));

        await ForwardAsync(caller);

        await caller.Holders.Received(1).FindHolderReplicaAsync(PluginHolderCalls.LeaseKey(PluginType, Instance, Resource), Arg.Any<CancellationToken>());
        var send = caller.Sends().Single().GetArguments();
        var (request, _) = PluginHolderCallWire.Read((string)send[2]!);
        request.PluginTypeId.Should().Be(PluginType);
        request.InstanceId.Should().Be(Instance);
        request.ResourceId.Should().Be(Resource);
        ((TimeSpan)send[3]!).Should().Be(caller.Gateway.CommandTimeout);
        ((TimeSpan)send[4]!).Should().BeLessThan((TimeSpan)send[3]!);
    }

    private sealed class ValueComparer : IEqualityComparer<DeviceCommandValue>
    {
        public static readonly ValueComparer Instance = new();

        public bool Equals(DeviceCommandValue? x, DeviceCommandValue? y) =>
            x is not null && y is not null && x with { TokensValue = null } == y with { TokensValue = null }
            && (x.TokensValue ?? []).SequenceEqual(y.TokensValue ?? []);

        public int GetHashCode(DeviceCommandValue obj) => obj.Key.GetHashCode(StringComparison.Ordinal);
    }
}
