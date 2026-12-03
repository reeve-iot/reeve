using AwesomeAssertions;
using Reeve.PluginHost.Instances;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class PoolRigDisposalTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Disposing_the_rig_waits_for_a_stop_that_is_slow_but_not_hung()
    {
        await using var scenario = await Scenario.BeginAsync();
        var slow = await scenario.CreateSlowStopAsync(("health", "hang"));
        await scenario.StartThroughHungHealthAsync(slow);

        await scenario.DisposeAndReleaseTheStopAsync();

        scenario.Ended(slow).IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task Disposing_the_rig_waits_for_the_stop_of_an_instance_whose_start_never_returned()
    {
        await using var scenario = await Scenario.BeginAsync();
        var slow = await scenario.CreateSlowStopAsync(("start", "hang"));
        var starting = scenario.Rig.StartInstanceAsync(slow);
        _ = starting.ContinueWith(task => task.Exception, TaskScheduler.Default);
        await scenario.Probe.WaitForLineAsync("starting");

        await scenario.DisposeAndReleaseTheStopAsync();

        scenario.Ended(slow).IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task Disposing_the_rig_waits_for_a_slow_stop_beside_an_instance_whose_stop_hangs()
    {
        await using var scenario = await Scenario.BeginAsync();
        var hung = Guid.NewGuid();
        await scenario.Rig.CreateAsync(scenario.Rig.CreateRequest(hung, null, ("stop", "hang")));
        await scenario.Rig.StartInstanceAsync(hung).WaitAsync(HangGuard);
        var slow = await scenario.CreateSlowStopAsync();
        await scenario.StartAsync(slow);

        await scenario.DisposeAndReleaseTheStopAsync();

        scenario.Ended(slow).IsCompleted.Should().BeTrue();
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly string gate;
        private Task? disposing;

        private Scenario(PoolRig rig)
        {
            Rig = rig;
            Probe = rig.NewProbe();
            gate = Path.Combine(Path.GetDirectoryName(Probe.Path)!, "stop.gate");
        }

        public PoolRig Rig { get; }

        public ProbeFile Probe { get; }

        public static async Task<Scenario> BeginAsync() => new(await PoolRig.StartAsync());

        public async Task<Guid> CreateSlowStopAsync(params (string Key, string Value)[] config)
        {
            var id = Guid.NewGuid();
            var request = Rig.CreateRequest(id, Probe, config);
            await Rig.CreateAsync(request with { Config = new Dictionary<string, string>(request.Config) { ["stop"] = "block:" + gate } }).WaitAsync(HangGuard);
            return id;
        }

        public Task StartAsync(Guid id) => Rig.StartInstanceAsync(id).WaitAsync(HangGuard);

        public async Task StartThroughHungHealthAsync(Guid id)
        {
            var starting = Rig.StartInstanceAsync(id);
            await Probe.WaitForLineAsync("health");
            await Rig.HostTime.WhenTimerCreated(PoolInstanceHost.HealthDeadline).WaitAsync(HangGuard);
            Rig.HostTime.Advance(PoolInstanceHost.HealthDeadline);
            await starting.WaitAsync(HangGuard);
        }

        public Task Ended(Guid id) => ended.GetValueOrDefault(id) ?? Task.CompletedTask;

        public async Task DisposeAndReleaseTheStopAsync()
        {
            foreach (var id in Rig.Host.InstanceIds)
            {
                ended[id] = Rig.Host.WhenCopyEnded(id);
            }

            disposing = Rig.DisposeAsync().AsTask();
            await Rig.HostTime.WhenTimerCreated(PoolInstanceHost.ShutdownBudget).WaitAsync(HangGuard);
            await File.WriteAllTextAsync(gate, "released by the test");
            await disposing.WaitAsync(HangGuard);
        }

        public async ValueTask DisposeAsync()
        {
            if (disposing is null)
            {
                if (Directory.Exists(Path.GetDirectoryName(gate)))
                {
                    await File.WriteAllTextAsync(gate, "released by the test");
                }

                disposing = Rig.DisposeAsync().AsTask();
            }

            await disposing.WaitAsync(HangGuard);
        }

        private readonly Dictionary<Guid, Task> ended = [];
    }
}
