using AwesomeAssertions;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginNative;
using Xunit;
using DrainRestoreRequest = Reeve.PluginHost.Protocol.Plugins.DrainRestoreRequest;
using PeerCallRequest = Reeve.PluginHost.Protocol.Plugins.PeerCallRequest;

namespace Reeve.PluginHost.Native.Tests;

public sealed class PeerTests(NativeBuild build) : BehaviourTests(build)
{
    private static readonly Guid Caller = Guid.Parse("77777777-7777-7777-7777-777777777777");

    [Theory]
    [InlineData("Grüße \"\\ \n", "answer")]
    [InlineData("", "answer")]
    [InlineData("refuse", HostFaultCodes.PeerFailed + ": Not today.")]
    [InlineData("broken", PluginCallCodes.PluginFailed)]
    public async Task A_call_of_another_plugin_is_answered(string payload, string expected) =>
        (await SameAsync(plugin => AskedAsync(plugin, payload)))[^1].Should().Contain(expected);

    [Theory]
    [InlineData("onward", 3)]
    [InlineData("own time", 0)]
    public async Task A_call_passed_on_counts_as_deep_as_the_call_it_belongs_to(string payload, int depth) =>
        (await SameAsync(plugin =>
        {
            plugin.Host.Answer(PeerTargets.Invoke, _ => new { result = "from the next" });
            return AskedAsync(plugin, payload);
        })).Should().Contain(line => line.StartsWith("host " + PeerTargets.Invoke) && line.Contains($"\"depth\":{depth}"));

    [Fact]
    public async Task One_instance_of_several_can_be_called() =>
        (await SameAsync(plugin =>
        {
            plugin.Host.Answer(PeerTargets.Invoke, _ => new { result = "from the one" });
            return AskedAsync(plugin, "one of them");
        }))[^1].Should().Contain("from the one");

    [Fact]
    public async Task The_plugins_that_take_calls_are_listed() =>
        (await SameAsync(plugin =>
        {
            plugin.Host.Answer(PeerTargets.List, _ => new { peers = new[] { new { instanceId = Caller, pluginTypeId = "next" }, new { instanceId = Side.ScopeId, pluginTypeId = "other" } } });
            return AskedAsync(plugin, "list");
        }))[^1].Should().Contain($"next={Caller},other={Side.ScopeId}");

    [Theory]
    [InlineData(HostFaultCodes.PeerNotAvailable, NativeErrorCodes.PeerNotAvailable)]
    [InlineData(HostFaultCodes.PeerAmbiguous, NativeErrorCodes.PeerAmbiguous)]
    [InlineData(HostFaultCodes.PeerFailed, NativeErrorCodes.PeerFailed)]
    [InlineData(HostFaultCodes.PermissionDenied, NativeErrorCodes.PermissionDenied)]
    [InlineData(PoolCallCodes.DeadlineExceeded, NativeErrorCodes.Timeout)]
    [InlineData(HostFaultCodes.HostFailed, NativeErrorCodes.Failed)]
    public async Task A_call_another_plugin_does_not_answer_fails_with_the_reason(string code, string expected) =>
        (await SameAsync(plugin =>
        {
            var data = new Dictionary<string, string>
            {
                [HostFaultData.PluginTypeId] = "next",
                [HostFaultData.Detail] = "It sleeps.",
                [HostFaultData.MatchCount] = "2",
                [HostFaultData.Permission] = "peers.invoke",
            };
            plugin.Host.Answer(PeerTargets.Invoke, _ => throw new PoolCallException(code, "The host says no.", data));
            return AskedAsync(plugin, "ask:next");
        }))[^1].Should().Contain($"\"{expected} ");

    [Fact]
    public async Task A_call_without_a_plugin_never_leaves_the_library() =>
        (await SameAsync(plugin => AskedAsync(plugin, "ask: "))).Should().NotContain(line => line.StartsWith("host " + PeerTargets.Invoke))
            .And.Contain(line => line.Contains(NativeErrorCodes.InvalidArgument));

    [Fact]
    public async Task A_plugin_without_the_grant_for_peers_is_told_so()
    {
        await using var plugin = await StartNativeAsync();
        await plugin.StartAsync();

        await PeerAsync(plugin, "ask:next");

        plugin.Lines[^1].Should().Contain($"{NativeErrorCodes.ServiceUnavailable} The service 'peers'");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Only_a_plugin_that_exposes_its_calls_can_be_called(bool exposes) =>
        new OperationRegistry(OperationGroups.All)
            .ContractsOf([NativeOperations.PeerCall.Name], new NativePluginFacts { ExposesPeerCalls = exposes })
            .Contains(InstanceContracts.PeerCalls).Should().Be(exposes);

    [Fact]
    public Task The_state_of_an_instance_is_handed_over_byte_by_byte() =>
        SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            (await CaptureAsync(plugin))!.State.Should().BeNull();
            foreach (var state in new[] { [], Enumerable.Range(0, 256).Select(value => (byte)value).ToArray() })
            {
                await RestoreAsync(plugin, state);
                (await CaptureAsync(plugin))!.State.Should().Equal(state);
            }
        });

    [Fact]
    public async Task The_next_process_takes_over_the_state_of_the_first() =>
        (await SameAsync(async (first, next) =>
        {
            await first.StartAsync();
            await RestoreAsync(first, [1, 2, 0]);
            await next.StartAsync();
            await RestoreAsync(next, (await CaptureAsync(first))!.State!);
            await CaptureAsync(next);
        }))[^1].Should().Contain(Convert.ToBase64String([1, 2, 0]));

    [Fact]
    public Task A_state_that_cannot_be_taken_or_given_fails() =>
        SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await RestoreAsync(plugin, [0xFF]);
            await RestoreAsync(plugin, [0xFE]);
            await CaptureAsync(plugin);
        });

    internal static Task PeerAsync(Side plugin, string payload) =>
        plugin.CallAsync(
            PeerTargets.Call,
            new PeerCallRequest(Side.InstanceId, "caller", Caller, payload, 3),
            PoolPluginJson.Default.PeerCallRequest,
            PoolPluginJson.Default.PeerCallResponse);

    private static async Task AskedAsync(Side plugin, string payload)
    {
        plugin.Facades = [HostFacades.Peers];
        await plugin.StartAsync();
        await PeerAsync(plugin, payload);
    }

    private static Task<DrainState?> CaptureAsync(Side plugin) =>
        plugin.CallAsync(DrainTargets.Capture, new InstanceRef(Side.InstanceId), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.DrainState);

    private static Task RestoreAsync(Side plugin, byte[] state) =>
        plugin.CallAsync(DrainTargets.Restore, new DrainRestoreRequest(Side.InstanceId, state), PoolPluginJson.Default.DrainRestoreRequest, PoolProtocolJson.Default.PoolEmpty);
}
