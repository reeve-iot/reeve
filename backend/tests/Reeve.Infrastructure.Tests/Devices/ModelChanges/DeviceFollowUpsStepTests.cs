using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelChanges;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class DeviceFollowUpsStepTests
{
    private readonly ICollapseStuckAlerts stuck = Substitute.For<ICollapseStuckAlerts>();

    private DeviceFollowUpsStep Step() => new(new ServiceCollection()
        .AddSingleton(stuck)
        .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());

    [Fact]
    public async Task Failing_follow_ups_do_not_stop_the_others_and_the_run_fails_with_their_names()
    {
        var run = () => Step().RunAsync(CancellationToken.None);

        (await run.Should().ThrowAsync<AggregateException>()).Which.Message
            .Should().Contain("device alerts,").And.Contain("helper reference alerts")
            .And.NotContain("stuck-collapse alerts");
        await stuck.Received(1).ReconcileAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stop_during_a_follow_up_starts_no_further_one()
    {
        using var stop = new CancellationTokenSource();
        stuck.ReconcileAsync(Arg.Any<CancellationToken>()).Returns<Task>(_ =>
        {
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        });

        var run = () => Step().RunAsync(stop.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
    }
}
