using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Tests.Configuration.Live;

namespace Reeve.Infrastructure.Tests.Automations.Reconciling;

public sealed class AutomationsConfigGroupTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_change_wakes_the_local_trigger_lanes()
    {
        var reloader = TestTriggerSync.Reloader();
        using var lane = reloader.SubscribeSyncRequests();
        await using var reaction = await RunningConfigReaction<AutomationState>.StartAsync(
            AutomationState.Build([], []), services => services.AddSingleton(reloader).AddAutomationsConfigGroup());
        (await lane.WaitAsync(HangGuard, CancellationToken.None)).Should().BeTrue();

        reaction.View.Set(AutomationState.Build([], []));

        (await lane.WaitAsync(HangGuard, CancellationToken.None)).Should().BeTrue();
    }
}
