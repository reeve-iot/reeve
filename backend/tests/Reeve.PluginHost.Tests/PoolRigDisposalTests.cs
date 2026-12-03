using AwesomeAssertions;
using Reeve.PluginHost.Instances;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class PoolRigDisposalTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Disposing_the_rig_waits_for_a_stop_that_is_slow_but_not_hung()
    {
        var rig = await PoolRig.StartAsync();
        var probe = rig.NewProbe();
        var gate = Path.Combine(Path.GetDirectoryName(probe.Path)!, "stop.gate");
        var id = Guid.NewGuid();
        var request = rig.CreateRequest(id, probe, ("health", "hang"));
        await rig.CreateAsync(request with { Config = new Dictionary<string, string>(request.Config) { ["stop"] = "block:" + gate } });
        var starting = rig.StartInstanceAsync(id);
        await probe.WaitForLineAsync("health");
        await rig.HostTime.WhenTimerCreated(PoolInstanceHost.HealthDeadline).WaitAsync(HangGuard);
        rig.HostTime.Advance(PoolInstanceHost.HealthDeadline);
        await starting.WaitAsync(HangGuard);
        var ended = rig.Host.WhenCopyEnded(id);

        var disposing = rig.DisposeAsync().AsTask();
        await rig.HostTime.WhenTimerCreated(PoolInstanceHost.ShutdownBudget).WaitAsync(HangGuard);
        await File.WriteAllTextAsync(gate, "released by the test");
        await disposing.WaitAsync(HangGuard);

        ended.IsCompleted.Should().BeTrue();
    }
}
