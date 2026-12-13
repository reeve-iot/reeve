using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls;

public sealed class PluginHolderCallRemoteObjectTests
{
    private const string PluginType = "midea-ac";
    private const string Resource = "192.168.1.20";
    private static readonly Guid Instance = Guid.Parse("00000000-0000-0000-0000-0000000000a1");

    [Fact]
    public async Task A_remote_object_never_runs_a_holder_call_here()
    {
        var rig = new HolderCallRig();
        var remote = rig.Run(PluginType, Instance);
        rig.Plugins.IsInstanceRunning(Instance).Returns(false);
        rig.Hold(PluginType, Instance, Resource);
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.on", true));
        var payload = PluginHolderCallWire.Write(PluginType, Instance, Resource, PluginHolderCall.Typed("dev-1", command));

        var reply = await rig.Calls.HandleAsync(payload, CancellationToken.None);

        reply.Should().Be(PluginHolderCallWire.NotHolder);
        await remote.DidNotReceiveWithAnyArgs().SendDeviceCommandAsync(default!, default(DeviceCommand)!, default);
    }
}
