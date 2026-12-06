using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls;

public sealed class PluginHolderCallHolderSideTests
{
    private const string PluginType = "midea-ac";
    private const string Resource = "192.168.1.20";
    private static readonly Guid Instance = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid OtherInstance = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
    private static readonly DeviceCommand Command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.on", true));

    private static string Payload(Guid instanceId, string resourceId = Resource, string pluginType = PluginType) =>
        PluginHolderCallWire.Write(pluginType, instanceId, resourceId, PluginHolderCall.Typed("dev-1", Command));

    [Fact]
    public async Task A_call_for_a_lease_the_named_instance_holds_runs_its_own_plugin_marked_as_forwarded()
    {
        var rig = new HolderCallRig();
        var plugin = rig.Run(PluginType, Instance);
        rig.Hold(PluginType, Instance, Resource);
        var forwardedDuringCall = false;
        plugin.SendDeviceCommandAsync("dev-1", Arg.Any<DeviceCommand>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                forwardedDuringCall = ForwardedPluginCall.IsRunning;
                return Task.CompletedTask;
            });

        var reply = await rig.Calls.HandleAsync(Payload(Instance), CancellationToken.None);

        reply.Should().Be(PluginHolderCallWire.Ok);
        await plugin.Received(1).SendDeviceCommandAsync("dev-1", Arg.Is<DeviceCommand>(c => c.Values.Single().BoolValue == true),
            Arg.Any<CancellationToken>());
        forwardedDuringCall.Should().BeTrue("the plugin runs a forwarded call, which may not hop again");
        ForwardedPluginCall.IsRunning.Should().BeFalse("the mark ends with the call");
    }

    [Fact]
    public async Task A_call_naming_another_instance_of_the_type_does_not_reach_the_instance_that_holds_the_resource()
    {
        var rig = new HolderCallRig();
        var caller = rig.Run(PluginType, Instance);
        var holder = rig.Run(PluginType, OtherInstance);
        rig.Hold(PluginType, OtherInstance, Resource);

        var refused = await rig.Calls.HandleAsync(Payload(Instance), CancellationToken.None);
        var control = await rig.Calls.HandleAsync(Payload(OtherInstance), CancellationToken.None);

        refused.Should().Be(PluginHolderCallWire.NotHolder, "a lease belongs to one instance; another instance's call never uses it");
        control.Should().Be(PluginHolderCallWire.Ok);
        await caller.DidNotReceiveWithAnyArgs().SendDeviceCommandAsync(default!, default(DeviceCommand)!, default);
        await holder.Received(1).SendDeviceCommandAsync("dev-1", Arg.Any<DeviceCommand>(), Arg.Any<CancellationToken>());
    }

    public enum Refusal
    {
        InstanceNotRunning,
        PluginTypeDiffers,
        NoLease,
        LeaseOnAnotherResource,
        LeaseLost,
        LeaseExpired,
    }

    [Theory]
    [InlineData(Refusal.InstanceNotRunning)]
    [InlineData(Refusal.PluginTypeDiffers)]
    [InlineData(Refusal.NoLease)]
    [InlineData(Refusal.LeaseOnAnotherResource)]
    [InlineData(Refusal.LeaseLost)]
    [InlineData(Refusal.LeaseExpired)]
    public async Task A_replica_that_does_not_run_the_instance_with_a_valid_lease_answers_not_holder_and_runs_nothing(Refusal refusal)
    {
        var rig = new HolderCallRig();
        var plugin = rig.Run(refusal == Refusal.PluginTypeDiffers ? "zigbee2mqtt" : PluginType, Instance);
        if (refusal == Refusal.InstanceNotRunning) rig.Plugins.GetInputPlugin(Instance).Returns((IInputPlugin?)null);
        var lease = refusal switch
        {
            Refusal.NoLease => null,
            Refusal.LeaseOnAnotherResource => rig.Hold(PluginType, Instance, "192.168.1.21"),
            _ => rig.Hold(PluginType, Instance, Resource),
        };
        if (refusal == Refusal.LeaseLost) lease!.Lose();
        if (refusal == Refusal.LeaseExpired) lease!.Expire();

        var reply = await rig.Calls.HandleAsync(Payload(Instance), CancellationToken.None);

        reply.Should().Be(PluginHolderCallWire.NotHolder);
        await plugin.DidNotReceiveWithAnyArgs().SendDeviceCommandAsync(default!, default(DeviceCommand)!, default);
    }

    public static TheoryData<Exception, string> PluginFailures() => new()
    {
        { new NotSupportedException("secret detail"), ForwardedPluginCall.NotSupported },
        { new ArgumentException("secret detail"), ForwardedPluginCall.InvalidArgument },
        { new TimeoutException("secret detail"), ForwardedPluginCall.Timeout },
        { new TaskCanceledException("secret detail", new TimeoutException()), ForwardedPluginCall.Timeout },
        { new InvalidOperationException("secret detail"), ForwardedPluginCall.Error },
        { new PluginHolderUnavailableException(Resource, PluginHolderUnavailableReason.AlreadyForwarded), ForwardedPluginCall.ForwardedAgain },
    };

    [Theory]
    [MemberData(nameof(PluginFailures))]
    public async Task A_plugin_failure_on_the_holder_answers_a_reason_code_and_no_exception_text(Exception failure, string reasonCode)
    {
        var rig = new HolderCallRig();
        var plugin = rig.Run(PluginType, Instance);
        rig.Hold(PluginType, Instance, Resource);
        plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<DeviceCommand>(), Arg.Any<CancellationToken>()).ThrowsAsync(failure);

        var reply = await rig.Calls.HandleAsync(Payload(Instance), CancellationToken.None);

        reply.Should().Be(PluginHolderCallWire.Failed(reasonCode));
        reply.Should().NotContain("secret");
    }

    [Fact]
    public async Task A_pooled_holder_that_forwards_again_answers_forwarded_again()
    {
        var rig = new HolderCallRig();
        var plugin = rig.Run(PluginType, Instance);
        rig.Hold(PluginType, Instance, Resource);
        plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<DeviceCommand>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PooledPluginCallException(PluginCallCodes.PluginForwardedAgain, "secret detail"));

        var reply = await rig.Calls.HandleAsync(Payload(Instance), CancellationToken.None);

        reply.Should().Be(PluginHolderCallWire.Failed(ForwardedPluginCall.ForwardedAgain));
        reply.Should().NotContain("secret");
    }

    [Fact]
    public async Task A_pooled_holder_that_refuses_an_argument_answers_invalid_argument()
    {
        var rig = new HolderCallRig();
        var plugin = rig.Run(PluginType, Instance);
        rig.Hold(PluginType, Instance, Resource);
        plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<DeviceCommand>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PooledPluginCallException(PluginCallCodes.PluginArgumentInvalid, "secret detail"));

        var reply = await rig.Calls.HandleAsync(Payload(Instance), CancellationToken.None);

        reply.Should().Be(PluginHolderCallWire.Failed(ForwardedPluginCall.InvalidArgument));
        reply.Should().NotContain("secret");
    }

    [Fact]
    public async Task A_forwarded_call_that_reaches_the_facility_again_is_refused_without_a_second_hop()
    {
        var holderRig = new HolderCallRig("replica-b");
        var plugin = holderRig.Run(PluginType, Instance);
        holderRig.Hold(PluginType, Instance, Resource);
        holderRig.HolderIs("replica-c");
        holderRig.RelayAnswers(new Reeve.Application.Abstractions.ReplicaRelayOutcome.Answered(PluginHolderCallWire.Ok));
        Exception? refusal = null;
        plugin.SendDeviceCommandAsync("dev-1", Arg.Any<DeviceCommand>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                refusal = await Record.ExceptionAsync(() => holderRig.Calls.ForwardAsync(
                    PluginType, Instance, "192.168.1.21", PluginHolderCall.Typed("dev-1", Command), call.Arg<CancellationToken>()));
                throw refusal!;
            });

        var reply = await holderRig.Calls.HandleAsync(Payload(Instance), CancellationToken.None);

        refusal.Should().BeOfType<PluginHolderUnavailableException>()
            .Which.Reason.Should().Be(PluginHolderUnavailableReason.AlreadyForwarded);
        reply.Should().Be(PluginHolderCallWire.Failed(ForwardedPluginCall.ForwardedAgain));
        holderRig.Sends().Should().BeEmpty("a forwarded call never takes a second hop");
        await holderRig.Holders.DidNotReceiveWithAnyArgs().FindHolderReplicaAsync(default!, default);

        await holderRig.Calls.ForwardAsync(PluginType, Instance, "192.168.1.21", PluginHolderCall.Typed("dev-1", Command), CancellationToken.None);
        holderRig.Sends().Should().ContainSingle("outside a forwarded call the same request is carried to its holder");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"pluginTypeId\":\"midea-ac\",\"instanceId\":\"00000000-0000-0000-0000-0000000000a1\",\"resourceId\":\"r\",\"verb\":\"reboot\"}")]
    [InlineData("{\"pluginTypeId\":\"midea-ac\",\"instanceId\":\"00000000-0000-0000-0000-0000000000a1\",\"resourceId\":\"r\",\"verb\":\"device-command\"}")]
    [InlineData("{\"instanceId\":\"00000000-0000-0000-0000-0000000000a1\",\"resourceId\":\"r\",\"verb\":\"resync\"}")]
    [InlineData("{\"pluginTypeId\":\"midea-ac\",\"instanceId\":\"00000000-0000-0000-0000-0000000000a1\",\"resourceId\":\"r\",\"verb\":\"device-command\",\"deviceSourceId\":\"dev-1\",\"command\":{\"deviceType\":9999,\"values\":[]}}")]
    [InlineData("{\"pluginTypeId\":\"midea-ac\",\"instanceId\":\"00000000-0000-0000-0000-0000000000a1\",\"resourceId\":\"r\",\"verb\":\"device-command\",\"deviceSourceId\":\"dev-1\",\"command\":{\"deviceType\":1,\"values\":[{\"key\":\"light.on\",\"kind\":9999,\"boolValue\":true}]}}")]
    [InlineData("{\"pluginTypeId\":\"midea-ac\",\"instanceId\":\"00000000-0000-0000-0000-0000000000a1\",\"resourceId\":\"r\",\"verb\":\"device-command\",\"deviceSourceId\":\"dev-1\",\"command\":{\"deviceType\":\"Light\",\"values\":[{\"key\":\"light.on\",\"kind\":\"Toggle\",\"boolValue\":true,\"aFieldANewerSenderAdded\":1}]}}")]
    [InlineData("{\"pluginTypeId\":\"midea-ac\",\"instanceId\":\"00000000-0000-0000-0000-0000000000a1\",\"resourceId\":\"r\",\"verb\":\"device-command\",\"deviceSourceId\":\"dev-1\",\"command\":{\"deviceType\":\"Light\",\"values\":[{\"key\":\"light.x\",\"kind\":\"AKindANewerSenderAdded\"}]}}")]
    public async Task A_call_the_holder_cannot_read_is_answered_unreadable_and_runs_nothing(string payload)
    {
        var rig = new HolderCallRig();
        var plugin = rig.Run(PluginType, Instance);
        rig.Hold(PluginType, Instance, "r");

        var reply = await rig.Calls.HandleAsync(payload, CancellationToken.None);

        reply.Should().Be(PluginHolderCallWire.Unreadable);
        plugin.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task The_forwarded_mark_ends_when_the_forwarded_call_returns()
    {
        var plugin = Substitute.For<IInputPlugin>();
        var markedInside = false;
        plugin.TriggerResyncAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            markedInside = ForwardedPluginCall.IsRunning;
            return Task.CompletedTask;
        });

        await ForwardedPluginCall.RunAsync(plugin, PluginHolderCall.Resync(), CancellationToken.None);

        markedInside.Should().BeTrue();
        ForwardedPluginCall.IsRunning.Should().BeFalse("the mark must not flow back to the dispatcher that ran the call");
    }

    [Fact]
    public void The_typed_device_command_crosses_builds_in_one_fixed_shape()
    {
        var command = new DeviceCommand(DeviceType.Light,
        [
            DeviceCommandValue.Toggle("light.on", true),
            DeviceCommandValue.Number("light.brightness", 40),
            DeviceCommandValue.Color("light.color", new ColorValue(255, 128, 0)),
            DeviceCommandValue.TokenSet("light.effects", ["a", "b"]),
        ]);
        const string golden =
            "{\"pluginTypeId\":\"midea-ac\",\"instanceId\":\"00000000-0000-0000-0000-0000000000a1\",\"resourceId\":\"192.168.1.20\","
            + "\"verb\":\"device-command\",\"deviceSourceId\":\"dev-1\",\"command\":{\"deviceType\":\"Light\",\"values\":["
            + "{\"key\":\"light.on\",\"kind\":\"Toggle\",\"boolValue\":true},"
            + "{\"key\":\"light.brightness\",\"kind\":\"Number\",\"numberValue\":40},"
            + "{\"key\":\"light.color\",\"kind\":\"Color\",\"colorValue\":{\"red\":255,\"green\":128,\"blue\":0,\"model\":0}},"
            + "{\"key\":\"light.effects\",\"kind\":\"TokenSet\",\"tokensValue\":[\"a\",\"b\"]}]}}";

        var written = PluginHolderCallWire.Write(PluginType, Instance, Resource, PluginHolderCall.Typed("dev-1", command));
        var (_, read) = PluginHolderCallWire.Read(golden);

        written.Should().Be(golden);
        read.Command!.DeviceType.Should().Be(DeviceType.Light);
        read.Command.Values.Select(v => v.Key).Should().Equal("light.on", "light.brightness", "light.color", "light.effects");
        read.Command.Values[3].TokensValue.Should().Equal("a", "b");
        read.Command.Values[2].ColorValue.Should().Be(new ColorValue(255, 128, 0));
    }
}
