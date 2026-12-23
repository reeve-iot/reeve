using AwesomeAssertions;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class LaunchedPluginTests(NativeBuild build)
{
    [Fact]
    public async Task A_plugin_works_within_the_limits_of_its_process()
    {
        await using var free = await NativeSide.StartAsync(build);
        await using var launched = await LaunchedSide.StartAsync(build);

        foreach (var side in new Side[] { free, launched })
        {
            await side.StartAsync(("name", "Hall"));
            await side.CallAsync(InputTargets.Command, new RawCommandRequest(Side.InstanceId, "lamp-1", "raw_state", """{"on":true}"""), PoolPluginJson.Default.RawCommandRequest, PoolProtocolJson.Default.PoolEmpty);
            await side.HttpAsync("/rules/sdk-version");
        }

        launched.Lines.Should().Equal(free.Lines).And.Contain(static line => line.StartsWith("host") && line.Contains("lamp-1"));
    }

    [Fact]
    public async Task A_plugin_ends_by_itself_when_the_pool_asks()
    {
        await using var launched = await LaunchedSide.StartAsync(build);
        await launched.StartAsync();

        var exit = await launched.EndAsync();

        exit.Text.Should().StartWith("The plugin's process ended with exit code 0.");
        launched.Crash.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_crash_of_the_plugin_ends_the_call_and_names_the_signal()
    {
        await using var launched = await LaunchedSide.StartAsync(build);
        await launched.StartAsync();

        await launched.HttpAsync("/rules/abort");

        (await launched.Ended.WaitAsync(TimeSpan.FromSeconds(60))).Text.Should().StartWith("The plugin's process was ended by the signal SIGABRT.");
        launched.Crash.IsCancellationRequested.Should().BeTrue();
        launched.Lines.Should().Contain(static line => line.StartsWith("failure") && line.Contains("session_ended"));
    }
}
