using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledInputPluginTests
{
    private const string Source = "dev-1";

    private static readonly DeviceCommand Command = DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("power", true));

    public static TheoryData<string> Verbs => new(PluginHolderCall.ResyncVerb, PluginHolderCall.RawDeviceCommandVerb, PluginHolderCall.DeviceCommandVerb);

    [Theory]
    [MemberData(nameof(Verbs))]
    public async Task A_call_made_inside_a_forwarded_call_is_sent_as_forwarded_and_any_other_is_not(string verb)
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        var input = instance.Plugin.TryGetCapability<IInputPlugin>()!;
        var call = verb switch
        {
            PluginHolderCall.ResyncVerb => PluginHolderCall.Resync(),
            PluginHolderCall.RawDeviceCommandVerb => PluginHolderCall.Raw(Source, "echo", "{}"),
            _ => PluginHolderCall.Typed(Source, Command),
        };

        await call.InvokeAsync(input, CancellationToken.None);
        await ForwardedPluginCall.RunAsync(input, call, CancellationToken.None);
        await call.InvokeAsync(input, CancellationToken.None);

        var (target, forwarded) = verb switch
        {
            PluginHolderCall.ResyncVerb => (PluginTargets.Resync, rig.Calls.RequestsTo<ResyncRequest>(PluginTargets.Resync).Select(request => request.Forwarded)),
            PluginHolderCall.RawDeviceCommandVerb => (PluginTargets.Command, rig.Calls.RequestsTo<RawCommandRequest>(PluginTargets.Command).Select(request => request.Forwarded)),
            _ => (PluginTargets.TypedCommand, rig.Calls.RequestsTo<TypedCommandRequest>(PluginTargets.TypedCommand).Select(request => request.Forwarded)),
        };
        forwarded.Should().Equal([false, true, false], target);
    }
}
