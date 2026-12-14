using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerHostLaneRaceLogTests
{
    private const string RefusalText = "The plugin type 'acme.pooled' runs in the pool 'side', hosted by replica 'reeve-2'. This replica cannot reach it (not_pool_host).";

    [Fact]
    public async Task The_race_refusal_is_logged_at_information_with_its_text_and_not_as_a_failed_start()
    {
        var log = new RecordingLog<TriggerSyncRunner>();
        var rig = new TriggerLaneRig(runnerLog: log);
        rig.PoolBecomesSingleCopyHostedHere();
        rig.Pooled.FailStartWith = PooledCallFailures.NotPoolHost(new PoolHostRefusal(RefusalText));
        var row = rig.Add(TriggerLaneRig.PooledTypeId);

        await rig.PassAsync(TriggerLoop.EveryReplica);

        log.At(LogLevel.Information).Should().Contain(line => line.Contains(RefusalText) && line.Contains(row.Id.ToString()));
        log.At(LogLevel.Error).Should().BeEmpty();
        log.Everything().Should().NotContain(line => line.Contains("Failed to start trigger"));
    }

    [Fact]
    public async Task The_race_refusal_still_leaves_an_arm_failure_that_goes_when_the_trigger_leaves_the_lane()
    {
        var rig = new TriggerLaneRig();
        rig.PoolBecomesSingleCopyHostedHere();
        rig.Pooled.FailStartWith = PooledCallFailures.NotPoolHost(new PoolHostRefusal(RefusalText));
        var row = rig.Add(TriggerLaneRig.PooledTypeId);
        await rig.PassAsync(TriggerLoop.EveryReplica);
        rig.Runner.ArmFailures[row.Id].Reason.Should().Be(TriggerArmFailureReason.Faulted);

        rig.PoolBecomesSingleCopyHostedElsewhere();
        await rig.PassAsync(TriggerLoop.EveryReplica);

        rig.Runner.ArmFailures.Should().NotContainKey(row.Id);
    }

    [Fact]
    public async Task Any_other_start_fault_is_still_logged_as_an_error()
    {
        var log = new RecordingLog<TriggerSyncRunner>();
        var rig = new TriggerLaneRig(runnerLog: log);
        rig.PoolBecomesSingleCopyHostedHere();
        rig.Pooled.FailStartWith = new InvalidOperationException("the pool refused the arm");
        rig.Add(TriggerLaneRig.PooledTypeId);

        await rig.PassAsync(TriggerLoop.EveryReplica);

        log.At(LogLevel.Error).Should().ContainSingle().Which.Should().Contain("Failed to start trigger");
    }
}
