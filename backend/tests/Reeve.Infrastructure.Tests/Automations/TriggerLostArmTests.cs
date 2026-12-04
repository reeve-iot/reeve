using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerLostArmTests
{
    private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(30);

    private static async Task<ParkedTriggerPlugin> ArmAsync(TriggerStartHarness h, int index)
    {
        var plugin = h.Plugin(index);
        var cycle = h.Runner.RunCycleAsync(CancellationToken.None);
        await plugin.Entered.Task.WaitAsync(WaitBound);
        plugin.Finish();
        await cycle.WaitAsync(WaitBound);
        return plugin;
    }

    [Fact]
    public async Task A_lost_arm_is_stopped_and_disposed_and_started_again_in_one_pass()
    {
        await using var h = await TriggerStartHarness.CreateAsync(1);
        var lost = await ArmAsync(h, 0);
        lost.IsLost = true;
        var successor = h.AddPlugin();

        var pass = h.Runner.RunCycleAsync(CancellationToken.None);
        await successor.Entered.Task.WaitAsync(WaitBound);
        lost.DisposeCalls.Should().Be(1, "the lost arm is gone before its successor starts");
        successor.Finish();
        await pass.WaitAsync(WaitBound);

        lost.StopCalls.Should().Be(1);
        lost.DisposeCalls.Should().Be(1);
        successor.StartCalls.Should().Be(1);
        h.FactoryCreateCalls.Should().Be(2);
        h.Runner.ArmFailures.Should().BeEmpty();
        await h.RemoveTriggerAsync(0);
        await h.Runner.RunCycleAsync(CancellationToken.None).WaitAsync(WaitBound);
        successor.StopCalls.Should().Be(1, "the successor is the armed trigger now");
        lost.StopCalls.Should().Be(1);
    }

    [Fact]
    public async Task An_arm_that_is_not_lost_is_left_alone()
    {
        await using var h = await TriggerStartHarness.CreateAsync(1);
        var armed = await ArmAsync(h, 0);

        await h.Runner.RunCycleAsync(CancellationToken.None).WaitAsync(WaitBound);

        armed.StopCalls.Should().Be(0);
        armed.DisposeCalls.Should().Be(0);
        h.FactoryCreateCalls.Should().Be(1);
    }

    [Fact]
    public async Task A_lost_arm_whose_restart_fails_is_retried_at_the_next_pass_and_alerts_only_after_the_existing_bound()
    {
        await using var h = await TriggerStartHarness.CreateAsync(1);
        var lost = await ArmAsync(h, 0);
        lost.IsLost = true;
        h.AddPlugin().Fail(new InvalidOperationException("the pool is not running"));

        await h.Runner.RunCycleAsync(CancellationToken.None).WaitAsync(WaitBound);

        lost.StopCalls.Should().Be(1);
        h.Runner.ArmFailures[h.TriggerIds[0]].Reason.Should().Be(TriggerArmFailureReason.Faulted);
        await h.Runner.ReconcileArmAlertsAsync(CancellationToken.None);
        h.OpenAlerts().Should().BeEmpty("the first failure of a lost arm is not yet one that persists");

        h.AddPlugin().Fail(new InvalidOperationException("the pool is not running"));
        await h.Runner.RunCycleAsync(CancellationToken.None).WaitAsync(WaitBound);
        h.FactoryCreateCalls.Should().Be(3, "the next pass arms the trigger again");
        await h.Runner.ReconcileArmAlertsAsync(CancellationToken.None);
        h.OpenAlerts().Should().BeEmpty("the failure is younger than the minimum age");

        h.Clock.Advance(TriggerSyncRunner.ArmAlertMinimumAge);
        h.AddPlugin().Fail(new InvalidOperationException("the pool is not running"));
        await h.Runner.RunCycleAsync(CancellationToken.None).WaitAsync(WaitBound);
        h.FactoryCreateCalls.Should().Be(4);
        await h.Runner.ReconcileArmAlertsAsync(CancellationToken.None);
        h.OpenAlerts().Should().ContainSingle("a failure that dates from the first attempt persists after the existing bound");
    }
}
