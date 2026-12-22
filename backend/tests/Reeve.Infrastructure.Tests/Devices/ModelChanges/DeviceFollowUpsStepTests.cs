using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.ModelChanges;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class DeviceFollowUpsStepTests
{
    private readonly IDeviceModelAlerts alerts = Substitute.For<IDeviceModelAlerts>();
    private readonly ICollapseStuckAlerts stuck = Substitute.For<ICollapseStuckAlerts>();
    private readonly IDeviceKeptForMetersAlerts kept = Substitute.For<IDeviceKeptForMetersAlerts>();

    private DeviceFollowUpsStep Step() => new(new ServiceCollection()
        .AddSingleton(alerts).AddSingleton(stuck).AddSingleton(kept)
        .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());

    [Fact]
    public async Task One_failing_follow_up_does_not_stop_the_others_and_the_run_fails_with_its_name()
    {
        alerts.ReconcileAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("alerts down"));

        var run = () => Step().RunAsync(CancellationToken.None);

        (await run.Should().ThrowAsync<AggregateException>()).Which.Message
            .Should().Contain("device alerts,").And.Contain("alerts down")
            .And.NotContain("stuck-collapse alerts").And.NotContain("kept-for-meters device alerts");
        await stuck.Received(1).ReconcileAsync(Arg.Any<CancellationToken>());
        await kept.Received(1).ReconcileAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stop_during_a_follow_up_starts_no_further_one()
    {
        using var stop = new CancellationTokenSource();
        alerts.ReconcileAsync(Arg.Any<CancellationToken>()).Returns<Task>(_ =>
        {
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        });

        var run = () => Step().RunAsync(stop.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        await stuck.DidNotReceiveWithAnyArgs().ReconcileAsync(default);
    }
}
