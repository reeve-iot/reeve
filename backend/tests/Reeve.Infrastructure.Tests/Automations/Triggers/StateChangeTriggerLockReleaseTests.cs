using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Triggers;

public sealed class StateChangeTriggerLockReleaseTests
{
    [Fact]
    public async Task A_fire_that_writes_its_own_helper_back_does_not_deadlock()
    {
        var feed = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var helperId = Guid.NewGuid();
        var plugin = new StateChangeTriggerPluginFactory(feed).Create(new Dictionary<string, string>
        {
            ["helperId"] = helperId.ToString(),
            ["toValue"] = "on",
        });

        var fires = 0;
        var context = new TriggerContext(Guid.NewGuid(), async (_, _, ct) =>
        {
            if (Interlocked.Increment(ref fires) == 1)
                await Emit("on", "off", ct);
        });
        await plugin.StartAsync(context, CancellationToken.None);

        await Emit("off", "off", CancellationToken.None);
        var publish = Emit("off", "on", CancellationToken.None);

        var finished = await Task.WhenAny(publish, Task.Delay(TimeSpan.FromSeconds(5)));
        finished.Should().BeSameAs(publish, "the trigger must not hold its lock while the fire writes the helper");
        fires.Should().Be(1, "switching the helper off is not an edge to 'on'");

        await plugin.DisposeAsync();

        Task Emit(string previous, string next, CancellationToken ct) =>
            HelperEventState.EmitChangeAsync(feed, helperId, "mode", null, previous, next, DateTimeOffset.UtcNow, ct);
    }
}
