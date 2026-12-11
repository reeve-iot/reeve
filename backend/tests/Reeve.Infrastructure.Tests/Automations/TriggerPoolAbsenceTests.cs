using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerPoolAbsenceTests
{
    private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(30);

    private static async Task CycleAsync(TriggerStartHarness h)
    {
        await h.Runner.RunCycleAsync(CancellationToken.None).WaitAsync(WaitBound);
    }

    private static void FailAway(TriggerStartHarness h, bool first, string poolId = "ghost")
    {
        var plugin = first ? h.Plugin(0) : h.AddPlugin();
        plugin.Fail(TestPoolLaunches.ChildFailures().PoolNotRunning(poolId));
    }

    [Fact]
    public async Task A_trigger_whose_outside_pool_is_away_logs_one_Information_line_for_the_stretch_and_no_Error()
    {
        var logger = new RecordingLogger<TriggerSyncRunner>();
        await using var h = await TriggerStartHarness.CreateAsync(1, logger);

        FailAway(h, first: true);
        await CycleAsync(h);
        FailAway(h, first: false);
        await CycleAsync(h);
        FailAway(h, first: false);
        await CycleAsync(h);

        h.FactoryCreateCalls.Should().Be(3);
        logger.Entries.Count(entry => entry.Level == LogLevel.Information && entry.Message.Contains("ghost", StringComparison.Ordinal)).Should().Be(1);
        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
        logger.Logged.Where(entry => entry.Level >= LogLevel.Information).Should().OnlyContain(entry => entry.Exception == null);
        h.Runner.ArmFailures[h.TriggerIds[0]].Reason.Should().Be(TriggerArmFailureReason.Faulted);
    }

    [Fact]
    public async Task A_trigger_whose_launched_pool_is_away_logs_one_Information_line_with_the_words_not_running_then_Debug_and_no_Error()
    {
        var logger = new RecordingLogger<TriggerSyncRunner>();
        await using var h = await TriggerStartHarness.CreateAsync(1, logger);

        FailAway(h, first: true, PoolIds.Default);
        await CycleAsync(h);
        FailAway(h, first: false, PoolIds.Default);
        await CycleAsync(h);
        FailAway(h, first: false, PoolIds.Default);
        await CycleAsync(h);

        h.FactoryCreateCalls.Should().Be(3);
        var information = logger.Entries.Where(entry => entry.Level == LogLevel.Information && entry.Message.Contains(PoolIds.Default, StringComparison.Ordinal)).ToList();
        information.Should().ContainSingle().Which.Message.Should().Contain(PoolFailures.NotRunningWords).And.NotContain(PoolFailures.NotConnectedWords);
        logger.Entries.Count(entry => entry.Level == LogLevel.Debug && entry.Message.Contains(PoolIds.Default, StringComparison.Ordinal)).Should().Be(2);
        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Theory]
    [InlineData(PoolIds.Default, PoolFailures.NotRunningWords, PoolFailures.NotConnectedWords)]
    [InlineData("garage", PoolFailures.NotConnectedWords, PoolFailures.NotRunningWords)]
    public async Task A_trigger_whose_pool_ended_during_the_verification_logs_one_Information_line_with_the_words_of_its_launch_then_Debug_and_no_Error(string poolId, string expected, string other)
    {
        var logger = new RecordingLogger<TriggerSyncRunner>();
        await using var h = await TriggerStartHarness.CreateAsync(1, logger);

        h.Plugin(0).Fail(TestPoolLaunches.ChildFailures().PoolEndedDuringVerification("fixture.type", poolId));
        await CycleAsync(h);
        h.AddPlugin().Fail(TestPoolLaunches.ChildFailures().PoolEndedDuringVerification("fixture.type", poolId));
        await CycleAsync(h);
        h.AddPlugin().Fail(TestPoolLaunches.ChildFailures().PoolEndedDuringVerification("fixture.type", poolId));
        await CycleAsync(h);

        var information = logger.Entries.Where(entry => entry.Level == LogLevel.Information && entry.Message.Contains(poolId, StringComparison.Ordinal)).ToList();
        information.Should().ContainSingle().Which.Message.Should().Contain(expected).And.NotContain(other);
        logger.Entries.Count(entry => entry.Level == LogLevel.Debug && entry.Message.Contains(poolId, StringComparison.Ordinal)).Should().Be(2);
        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_trigger_whose_describe_overran_in_a_pool_that_is_up_is_an_Error_because_the_pool_is_not_absent()
    {
        var logger = new RecordingLogger<TriggerSyncRunner>();
        await using var h = await TriggerStartHarness.CreateAsync(1, logger);

        h.Plugin(0).Fail(TestPoolLaunches.ChildFailures().DescribeOverran("fixture.type", PoolIds.Default, TimeSpan.FromSeconds(30)));
        await CycleAsync(h);

        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Error);
        logger.Entries.Should().NotContain(entry => entry.Level == LogLevel.Information && entry.Message.Contains(PoolIds.Default, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_trigger_that_waited_for_its_pool_arms_when_the_pool_has_published_and_logs_again_for_a_later_absence()
    {
        var logger = new RecordingLogger<TriggerSyncRunner>();
        await using var h = await TriggerStartHarness.CreateAsync(1, logger);
        FailAway(h, first: true);
        await CycleAsync(h);

        var armed = h.AddPlugin();
        armed.Finish();
        await CycleAsync(h);

        h.Runner.ArmFailures.Should().BeEmpty();
        armed.StartCalls.Should().Be(1);

        armed.IsLost = true;
        FailAway(h, first: false);
        await CycleAsync(h);

        logger.Entries.Count(entry => entry.Level == LogLevel.Information && entry.Message.Contains("ghost", StringComparison.Ordinal)).Should().Be(2);
        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_stretch_that_ends_in_another_failure_logs_the_next_absence_again()
    {
        var logger = new RecordingLogger<TriggerSyncRunner>();
        await using var h = await TriggerStartHarness.CreateAsync(1, logger);
        FailAway(h, first: true);
        await CycleAsync(h);

        h.AddPlugin().Fail(new InvalidOperationException("broken"));
        await CycleAsync(h);
        FailAway(h, first: false);
        await CycleAsync(h);

        logger.Entries.Count(entry => entry.Level == LogLevel.Information && entry.Message.Contains("ghost", StringComparison.Ordinal)).Should().Be(2);
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public async Task A_trigger_whose_start_hit_the_bound_logs_its_next_absence_again()
    {
        var logger = new RecordingLogger<TriggerSyncRunner>();
        await using var h = await TriggerStartHarness.CreateAsync(1, logger);
        FailAway(h, first: true);
        await CycleAsync(h);

        var hung = h.AddPlugin();
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await hung.Entered.Task.WaitAsync(WaitBound);
        await h.WaitForStartTimerAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await cycle.WaitAsync(WaitBound);
        var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Runner.PendingStartCleared += id =>
        {
            if (id == h.TriggerIds[0]) cleared.TrySetResult();
        };
        hung.Finish();
        await hung.Disposed.Task.WaitAsync(WaitBound);
        await cleared.Task.WaitAsync(WaitBound);

        FailAway(h, first: false);
        await CycleAsync(h);

        logger.Entries.Count(entry => entry.Level == LogLevel.Information && entry.Message.Contains("ghost", StringComparison.Ordinal)).Should().Be(2);
    }

    [Fact]
    public async Task A_start_failure_of_a_trigger_that_is_not_waiting_for_a_pool_is_still_an_Error()
    {
        var logger = new RecordingLogger<TriggerSyncRunner>();
        await using var h = await TriggerStartHarness.CreateAsync(1, logger);

        h.Plugin(0).Fail(new InvalidOperationException("broken"));
        await CycleAsync(h);

        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Error);
    }
}
