using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Onboarding;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Onboarding;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Xunit;

namespace Reeve.Infrastructure.Tests.Onboarding;

public sealed class OnboardingSessionMaintenanceJobTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private readonly CountingTime time = new();
    private readonly IOnboardingSessionStore store = Substitute.For<IOnboardingSessionStore>();
    private readonly IServiceScopeFactory scopeFactory = Substitute.For<IServiceScopeFactory>();

    public OnboardingSessionMaintenanceJobTests()
    {
        store.ExpireIdlePendingAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(0));
        store.TimeOutStuckCommissioningAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(0));
        store.TimeOutUncorrelatedCommissioningAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(0));
        store.PurgeTerminalAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(0));
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(IOnboardingSessionStore)).Returns(store);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        scopeFactory.CreateScope().Returns(scope);
    }

    private OnboardingSessionMaintenanceJob Job(int intervalSeconds = 60) =>
        new(scopeFactory, Options.Create(new OnboardingSessionOptions { SweepIntervalSeconds = intervalSeconds }), time,
            NullLogger<OnboardingSessionMaintenanceJob>.Instance);

    [Fact]
    public async Task A_pass_fires_every_sweep_once()
    {
        await Job().RunSweepsOnceAsync(CancellationToken.None);

        await store.Received(1).ExpireIdlePendingAsync(Arg.Any<CancellationToken>());
        await store.Received(1).TimeOutStuckCommissioningAsync(Arg.Any<CancellationToken>());
        await store.Received(1).TimeOutUncorrelatedCommissioningAsync(Arg.Any<CancellationToken>());
        await store.Received(1).PurgeTerminalAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stop_between_sweeps_runs_no_further_sweep()
    {
        using var stop = new CancellationTokenSource();
        store.TimeOutStuckCommissioningAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            stop.Cancel();
            return Task.FromResult(0);
        });

        var pass = () => Job().RunSweepsOnceAsync(stop.Token);

        await pass.Should().ThrowAsync<OperationCanceledException>();
        await store.DidNotReceiveWithAnyArgs().TimeOutUncorrelatedCommissioningAsync(default);
        await store.DidNotReceiveWithAnyArgs().PurgeTerminalAsync(default);
    }

    [Fact]
    public async Task While_owned_the_job_sweeps_each_interval_and_no_pass_starts_after_the_tenure_ended()
    {
        var host = new JobUnit<OnboardingSessionMaintenanceJob>(
            Job(), new HeldUnitKinds(), time, NullLogger<JobUnit<OnboardingSessionMaintenanceJob>>.Instance);
        var context = new TestOwnedContext(OnboardingSessionMaintenanceJob.Key);
        using var stop = new CancellationTokenSource();

        var run = host.OnAcquiredAsync(context, stop.Token);
        await CountingTime.UntilAsync(() => time.Timers >= 1, "the first wait is registered");
        store.ReceivedCalls().Should().BeEmpty("the first sweep waits one interval");
        time.Advance(Interval);
        await CountingTime.UntilAsync(() => store.ReceivedCalls().Count() == 4, "one pass ran its four sweeps");
        await CountingTime.UntilAsync(() => time.Timers >= 2, "the second wait is registered");
        time.Advance(Interval);
        await CountingTime.UntilAsync(() => store.ReceivedCalls().Count() == 8, "the next interval runs the next pass");

        await stop.CancelAsync();
        await host.OnLostAsync(context);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        time.Advance(Interval * 3);

        store.ReceivedCalls().Count().Should().Be(8);
    }

    [Fact]
    public async Task A_cancellation_that_is_not_the_stop_does_not_end_the_loop()
    {
        var calls = 0;
        store.ExpireIdlePendingAsync(Arg.Any<CancellationToken>()).Returns<Task<int>>(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                throw new OperationCanceledException(new CancellationToken(canceled: true));
            return Task.FromResult(0);
        });
        var host = new JobUnit<OnboardingSessionMaintenanceJob>(
            Job(), new HeldUnitKinds(), time, NullLogger<JobUnit<OnboardingSessionMaintenanceJob>>.Instance);
        var context = new TestOwnedContext(OnboardingSessionMaintenanceJob.Key);
        using var stop = new CancellationTokenSource();

        var run = host.OnAcquiredAsync(context, stop.Token);
        await CountingTime.UntilAsync(() => time.Timers >= 1, "the first wait is registered");
        time.Advance(Interval);
        await CountingTime.UntilAsync(() => Volatile.Read(ref calls) == 1, "the first sweep ran and was cancelled");
        await CountingTime.UntilAsync(() => time.Timers >= 2, "the loop waits for the next interval");
        time.Advance(Interval);
        await CountingTime.UntilAsync(() => Volatile.Read(ref calls) == 2, "the loop ran the next sweep");

        await stop.CancelAsync();
        await host.OnLostAsync(context);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
