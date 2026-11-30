using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class DeviceModelRetentionJobTests
{
    private readonly CountingTime time = new();
    private readonly IDeviceModelJobStore store = Substitute.For<IDeviceModelJobStore>();
    private readonly IDeviceModelAlerts alerts = Substitute.For<IDeviceModelAlerts>();
    private readonly ICollapseStuckAlerts stuck = Substitute.For<ICollapseStuckAlerts>();
    private readonly IDeviceKeptForMetersAlerts kept = Substitute.For<IDeviceKeptForMetersAlerts>();

    private DeviceModelRetentionJob Job()
    {
        var services = new ServiceCollection().AddSingleton(store).AddSingleton(alerts).AddSingleton(stuck).AddSingleton(kept).BuildServiceProvider();
        return new DeviceModelRetentionJob(
            services.GetRequiredService<IServiceScopeFactory>(), Options.Create(new DeviceModelOptions()), time,
            NullLogger<DeviceModelRetentionJob>.Instance);
    }

    [Fact]
    public async Task A_purge_that_throws_still_heals_the_device_alerts_for_the_pass()
    {
        store.DeleteExpiredAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("purge down"));

        var run = () => Job().RunOnceAsync(new RetiredDevicePurgeCursor(), CancellationToken.None);

        await run.Should().ThrowAsync<InvalidOperationException>();
        await alerts.Received(1).ReconcileAsync(Arg.Any<CancellationToken>());
        await stuck.Received(1).ReconcileAsync(Arg.Any<CancellationToken>());
        await kept.Received(1).ReconcileAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_device_alert_reconciliation_does_not_starve_the_stuck_collapse_reconciliation()
    {
        alerts.ReconcileAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("alerts down"));
        store.DeleteExpiredAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("purge down"));

        var run = () => Job().RunOnceAsync(new RetiredDevicePurgeCursor(), CancellationToken.None);

        await run.Should().ThrowAsync<InvalidOperationException>();
        await stuck.Received(1).ReconcileAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stop_during_the_purge_heals_no_alerts()
    {
        using var stop = new CancellationTokenSource();
        store.DeleteExpiredAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns<Task<int>>(_ =>
        {
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        });

        var run = () => Job().RunOnceAsync(new RetiredDevicePurgeCursor(), stop.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        await alerts.DidNotReceiveWithAnyArgs().ReconcileAsync(default);
        await stuck.DidNotReceiveWithAnyArgs().ReconcileAsync(default);
    }

    [Fact]
    public async Task While_owned_the_job_purges_at_the_start_and_every_minute_and_stops_with_the_tenure()
    {
        store.DeleteExpiredAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("purge reached"));
        var job = Job();
        var host = new JobUnit<DeviceModelRetentionJob>(job, new HeldUnitKinds(), time, NullLogger<JobUnit<DeviceModelRetentionJob>>.Instance);
        var context = new TestOwnedContext(DeviceModelRetentionJob.Key);
        using var stop = new CancellationTokenSource();

        var run = host.OnAcquiredAsync(context, stop.Token);
        await CountingTime.UntilAsync(() => alerts.ReceivedCalls().Count() == 1, "the first pass runs at the start of the tenure");
        await CountingTime.UntilAsync(() => time.Timers >= 2, "the error backoff is waited on the clock");
        time.Advance(new DeviceModelOptions().ErrorBackoff);
        time.Advance(DeviceModelRetentionJob.Interval);
        await CountingTime.UntilAsync(() => alerts.ReceivedCalls().Count() == 2, "the next tick runs a pass");

        await stop.CancelAsync();
        await host.OnLostAsync(context);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        var passes = alerts.ReceivedCalls().Count();
        time.Advance(DeviceModelRetentionJob.Interval * 3);

        alerts.ReceivedCalls().Count().Should().Be(passes, "no pass starts once the tenure ended");
    }
}
