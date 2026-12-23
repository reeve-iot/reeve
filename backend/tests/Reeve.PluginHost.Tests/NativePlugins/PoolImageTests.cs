using AwesomeAssertions;
using Xunit;

namespace Reeve.PluginHost.Tests.NativePlugins;

public sealed class PoolImageTests
{
    [Fact]
    public async Task No_plugin_can_reach_the_diagnostics_of_the_pool()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("REEVE_TEST_POOL_IMAGE") == "1", "This test runs in the image of the pool, with its environment.");

        var sockets = await File.ReadAllLinesAsync("/proc/net/unix", TestContext.Current.CancellationToken);

        sockets.Should().NotContain(static socket => socket.Contains("dotnet-diagnostic", StringComparison.Ordinal));
    }
}
