using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Application.Tests.ReplicaStatus;

public sealed class ReplicaBootStatePrunerTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private static readonly TimeSpan Window = TimeSpan.FromHours(24);

    private readonly IReplicaBootStateStore bootState = Substitute.For<IReplicaBootStateStore>();
    private readonly IReplicaRosterReader rosterReader = Substitute.For<IReplicaRosterReader>();
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly ReplicaBootStatePruner pruner;

    public ReplicaBootStatePrunerTests()
    {
        clock.UtcNow.Returns(Now);
        bootState.RemoveIfUnchangedAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(true));
        pruner = new ReplicaBootStatePruner(bootState, rosterReader, clock, NullLogger<ReplicaBootStatePruner>.Instance);
    }

    private static ReplicaBootStateRow Row(string id, TimeSpan? bootedAgo = null, TimeSpan? seenLiveAgo = null, TimeSpan? failedAgo = null) =>
        new(id, failedAgo is null ? 0 : 3, bootedAgo is { } booted ? Now - booted : null, failedAgo is { } failed ? Now - failed : null,
            failedAgo is null ? null : "boom", seenLiveAgo is { } seen ? Now - seen : null);

    private static TimeSpan Days(int days) => TimeSpan.FromDays(days);

    private void Given(string[] live, params ReplicaBootStateRow[] rows)
    {
        bootState.ReadAllAsync(default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>(rows));
        rosterReader.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(ReplicaRoster.Compose("reeve-0", rows,
            live.Select(id => new ReplicaMember(id, "1.0.0", Now)).ToArray(), new Dictionary<string, ReplicaStatusReport>(), Now, Window)));
    }

    private Task<int> Prune() => pruner.PruneAsync(Retention, CancellationToken.None);

    [Fact]
    public async Task A_replica_last_seen_live_eight_days_ago_is_removed_only_if_its_row_is_unchanged()
    {
        var gone = Row("reeve-1", bootedAgo: Days(30), seenLiveAgo: Days(8));
        Given(["reeve-0"], Row("reeve-0", bootedAgo: Days(30), seenLiveAgo: TimeSpan.Zero), gone);

        (await Prune()).Should().Be(1);

        await bootState.Received(1).RemoveIfUnchangedAsync(gone, Arg.Any<CancellationToken>());
        await bootState.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_long_running_replica_that_died_hard_keeps_its_row_for_the_full_retention_after_its_last_sighting()
    {
        Given(["reeve-0"], Row("reeve-0"), Row("reeve-1", bootedAgo: Days(20), seenLiveAgo: Days(6)));

        (await Prune()).Should().Be(0);
    }

    [Fact]
    public async Task A_replica_silent_for_twenty_five_hours_is_history_and_still_kept()
    {
        Given(["reeve-0"], Row("reeve-0"), Row("reeve-1", bootedAgo: Days(20), seenLiveAgo: TimeSpan.FromHours(25)));

        (await Prune()).Should().Be(0);
        await rosterReader.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    [Fact]
    public async Task A_row_that_changed_since_it_was_read_is_not_counted_as_pruned()
    {
        Given(["reeve-0"], Row("reeve-0"), Row("reeve-1", seenLiveAgo: Days(9)));
        bootState.RemoveIfUnchangedAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(false));

        (await Prune()).Should().Be(0);
    }

    [Fact]
    public async Task A_row_stays_while_its_replica_is_live_however_old_its_stamps_are()
    {
        Given(["reeve-0", "reeve-1"], Row("reeve-0", bootedAgo: Days(30), seenLiveAgo: Days(30)), Row("reeve-1", bootedAgo: Days(30), seenLiveAgo: Days(30)));

        (await Prune()).Should().Be(0);
        await bootState.DidNotReceiveWithAnyArgs().RemoveIfUnchangedAsync(default!, default);
    }

    [Fact]
    public async Task A_crash_loop_that_is_never_live_but_keeps_failing_to_boot_is_not_pruned()
    {
        var crashLooping = Row("reeve-2", bootedAgo: Days(99), failedAgo: TimeSpan.FromMinutes(1));
        Given(["reeve-0"], Row("reeve-0", bootedAgo: Days(1)), crashLooping);

        (await Prune()).Should().Be(0);
        await bootState.DidNotReceiveWithAnyArgs().RemoveIfUnchangedAsync(default!, default);
    }

    [Fact]
    public async Task A_crash_loop_killed_before_it_can_write_a_failure_is_kept_by_the_boot_attempt_stamp()
    {
        Given(["reeve-0"], Row("reeve-0"), Row("reeve-2", bootedAgo: Days(99), seenLiveAgo: TimeSpan.FromMinutes(2)));

        (await Prune()).Should().Be(0);
    }

    [Fact]
    public async Task A_row_without_any_time_stays_because_its_age_is_unknown()
    {
        Given(["reeve-0"], Row("reeve-0"), new ReplicaBootStateRow("unknown-age", 0, null, null, null));

        (await Prune()).Should().Be(0);
    }

    [Fact]
    public async Task A_roster_that_cannot_be_read_prunes_nothing_and_does_not_throw()
    {
        bootState.ReadAllAsync(default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>([Row("reeve-1", seenLiveAgo: Days(30))]));
        rosterReader.ReadAsync(default).ReturnsForAnyArgs(Task.FromException<ReplicaRoster>(new InvalidOperationException("redis is down")));

        (await Prune()).Should().Be(0);
        await bootState.DidNotReceiveWithAnyArgs().RemoveIfUnchangedAsync(default!, default);
    }
}
