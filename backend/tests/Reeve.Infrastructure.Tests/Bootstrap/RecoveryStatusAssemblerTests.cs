using AwesomeAssertions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Bootstrap;
using Xunit;

namespace Reeve.Infrastructure.Tests.Bootstrap;

public sealed class RecoveryStatusAssemblerTests
{
    private static readonly BootState FleetGlobal = new(
        ConsecutiveFailures: 3,
        LastSuccessfulBootUtc: DateTimeOffset.UnixEpoch,
        LastFailureUtc: DateTimeOffset.UnixEpoch.AddHours(1),
        LastFailureReason: "boom");

    private static ReplicaBootStateRow Row(string id, int failures) =>
        new(id, failures, DateTimeOffset.UnixEpoch, null, null);

    [Fact]
    public void The_per_process_safe_mode_facts_are_attributed_to_the_serving_replica()
    {
        var response = RecoveryStatusAssembler.Build(
            currentReplicaId: "reeve-backend-1",
            safeModeActive: true,
            safeModeReason: "Auto-engaged after 2 consecutive boot failures.",
            FleetGlobal,
            [Row("reeve-backend-0", 0), Row("reeve-backend-1", 2)],
            autoEngageThreshold: 2,
            runningSafeMode: null);

        response.ReplicaId.Should().Be("reeve-backend-1");
        response.SafeMode.Should().BeTrue();
        response.Reason.Should().Be("Auto-engaged after 2 consecutive boot failures.");
        response.Replicas.Should().ContainSingle(r => r.IsCurrent).Which.ReplicaId.Should().Be("reeve-backend-1");
    }

    [Fact]
    public void The_fleet_view_is_identical_no_matter_which_replica_answers()
    {
        ReplicaBootStateRow[] rows = [Row("reeve-backend-0", 0), Row("reeve-backend-1", 2)];

        var fromHealthy = RecoveryStatusAssembler.Build("reeve-backend-0", false, null, FleetGlobal, rows, 2, null);
        var fromBroken = RecoveryStatusAssembler.Build("reeve-backend-1", true, "safe", FleetGlobal, rows, 2, null);

        fromHealthy.Replicas.Select(r => (r.ReplicaId, r.ConsecutiveFailures, r.AtAutoEngageThreshold))
            .Should().Equal(fromBroken.Replicas.Select(r => (r.ReplicaId, r.ConsecutiveFailures, r.AtAutoEngageThreshold)));

        fromHealthy.Replicas.Should().ContainSingle(r => r.AtAutoEngageThreshold)
            .Which.ReplicaId.Should().Be("reeve-backend-1");
        fromBroken.Replicas.Should().ContainSingle(r => r.AtAutoEngageThreshold)
            .Which.ReplicaId.Should().Be("reeve-backend-1");
    }

    [Fact]
    public void A_replica_below_the_threshold_is_not_flagged()
    {
        var response = RecoveryStatusAssembler.Build(
            "reeve-backend-0", false, null, FleetGlobal, [Row("reeve-backend-0", 1)], autoEngageThreshold: 2, runningSafeMode: null);

        response.Replicas.Should().NotBeEmpty().And.OnlyContain(r => !r.AtAutoEngageThreshold);
        response.AutoEngageThreshold.Should().Be(2);
    }

    [Fact]
    public void A_zero_or_negative_threshold_never_flags_a_replica()
    {
        var response = RecoveryStatusAssembler.Build(
            "reeve-backend-0", false, null, FleetGlobal, [Row("reeve-backend-0", 0)], autoEngageThreshold: 0, runningSafeMode: null);

        response.Replicas.Should().NotBeEmpty().And.OnlyContain(r => !r.AtAutoEngageThreshold);
    }

    [Fact]
    public void The_serving_replica_appears_even_before_it_has_written_a_boot_row()
    {
        var response = RecoveryStatusAssembler.Build(
            "reeve-backend-1", false, null, FleetGlobal, [Row("reeve-backend-0", 0)], autoEngageThreshold: 2, runningSafeMode: null);

        response.Replicas.Should().HaveCount(2);
        response.Replicas.Should().ContainSingle(r => r.ReplicaId == "reeve-backend-1").Which.IsCurrent.Should().BeTrue();
    }

    [Fact]
    public void The_fleet_global_counters_are_still_reported_unchanged()
    {
        var response = RecoveryStatusAssembler.Build(
            "reeve-backend-0", false, null, FleetGlobal, [Row("reeve-backend-0", 0)], 2, null);

        response.ConsecutiveFailures.Should().Be(3);
        response.LastFailureReason.Should().Be("boom");
        response.LastFailureUtc.Should().Be(DateTimeOffset.UnixEpoch.AddHours(1));
    }

    [Fact]
    public void Each_replicas_safe_mode_comes_from_its_own_running_process_whichever_replica_answers()
    {
        ReplicaBootStateRow[] rows = [Row("reeve-backend-0", 0), Row("reeve-backend-1", 0), Row("reeve-backend-2", 0)];
        var running = new Dictionary<string, bool> { ["reeve-backend-0"] = false, ["reeve-backend-1"] = true };

        var fromHealthy = RecoveryStatusAssembler.Build("reeve-backend-0", false, null, FleetGlobal, rows, 2, running);
        var fromBroken = RecoveryStatusAssembler.Build("reeve-backend-1", true, "safe", FleetGlobal, rows, 2, running);

        foreach (var response in new[] { fromHealthy, fromBroken })
        {
            response.Replicas.Select(r => (r.ReplicaId, r.SafeMode)).Should().Equal(
                ("reeve-backend-0", false), ("reeve-backend-1", true), ("reeve-backend-2", (bool?)null));
        }
    }

    [Fact]
    public void Without_the_directory_a_peers_safe_mode_is_unknown_and_the_answering_replicas_is_its_own()
    {
        var response = RecoveryStatusAssembler.Build(
            "reeve-backend-1", true, "safe", FleetGlobal, [Row("reeve-backend-0", 0), Row("reeve-backend-1", 0)], 2, null);

        response.Replicas.Select(r => (r.ReplicaId, r.SafeMode)).Should().Equal(
            ("reeve-backend-0", (bool?)null), ("reeve-backend-1", true));
    }
}
