using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Application.Tests.ReplicaStatus;

public sealed class PoolReplicaWatchTests
{
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero));

    private PoolReplicaWatch Judge(PoolSilos silos, int replicas, PoolReplicaWatch previous) =>
        PoolReplicaWatch.Of(silos, replicas, previous, time.GetUtcNow());

    private static PoolSilos Active(int count) => new PoolSilos.Counted(count);

    private static PoolSilos Unreadable() => new PoolSilos.Unreadable();

    private PoolReplicaWatch Start(int active, int replicas) => Judge(Active(active), replicas, new PoolReplicaWatch.Unobserved());

    [Fact]
    public void A_pool_with_every_replica_active_is_full()
    {
        Start(3, 3).Should().BeOfType<PoolReplicaWatch.Full>();
    }

    [Fact]
    public void More_active_silos_than_replicas_is_full()
    {
        Start(4, 3).Should().BeOfType<PoolReplicaWatch.Full>();
    }

    [Fact]
    public void One_of_three_active_starts_a_short_stretch_at_the_first_sight()
    {
        var watch = Start(1, 3);

        watch.Should().Be(new PoolReplicaWatch.ShortSince(time.GetUtcNow(), 1, 3));
    }

    [Fact]
    public void One_of_three_active_for_exactly_two_minutes_is_still_short()
    {
        var first = Start(1, 3);
        time.Advance(PoolReplicaWatch.DegradedAfter);

        Judge(Active(1), 3, first).Should().BeOfType<PoolReplicaWatch.ShortSince>();
    }

    [Fact]
    public void One_of_three_active_for_more_than_two_minutes_is_degraded_with_its_counts()
    {
        var first = Start(1, 3);
        var since = time.GetUtcNow();
        time.Advance(PoolReplicaWatch.DegradedAfter + TimeSpan.FromSeconds(1));

        Judge(Active(1), 3, first).Should().Be(new PoolReplicaWatch.Degraded(since, 1, 3));
    }

    [Fact]
    public void A_degraded_pool_that_loses_another_replica_keeps_its_start_and_takes_the_new_count()
    {
        var first = Start(2, 3);
        var since = time.GetUtcNow();
        time.Advance(TimeSpan.FromMinutes(3));
        var degraded = Judge(Active(2), 3, first);
        time.Advance(TimeSpan.FromSeconds(30));

        Judge(Active(1), 3, degraded).Should().Be(new PoolReplicaWatch.Degraded(since, 1, 3));
    }

    [Fact]
    public void Every_replica_active_again_clears_a_degraded_pool_at_that_pass()
    {
        var first = Start(1, 3);
        time.Advance(TimeSpan.FromMinutes(5));
        var degraded = Judge(Active(1), 3, first);
        degraded.Should().BeOfType<PoolReplicaWatch.Degraded>();
        time.Advance(TimeSpan.FromSeconds(30));

        Judge(Active(3), 3, degraded).Should().BeOfType<PoolReplicaWatch.Full>();
    }

    [Fact]
    public void A_flicker_back_to_full_restarts_the_two_minutes()
    {
        var first = Start(1, 3);
        time.Advance(TimeSpan.FromSeconds(90));
        var full = Judge(Active(3), 3, first);
        time.Advance(TimeSpan.FromSeconds(30));
        var again = Judge(Active(1), 3, full);
        var since = time.GetUtcNow();
        time.Advance(TimeSpan.FromSeconds(100));

        Judge(Active(1), 3, again).Should().Be(new PoolReplicaWatch.ShortSince(since, 1, 3));
    }

    [Fact]
    public void A_failed_read_keeps_the_stretch_and_keeps_it_ageing()
    {
        var first = Start(1, 3);
        var since = time.GetUtcNow();
        time.Advance(TimeSpan.FromSeconds(90));
        var unread = Judge(Unreadable(), 3, first);
        unread.Should().Be(new PoolReplicaWatch.ShortSince(since, 1, 3));
        time.Advance(TimeSpan.FromSeconds(60));

        Judge(Unreadable(), 3, unread).Should().Be(new PoolReplicaWatch.Degraded(since, 1, 3));
    }

    [Fact]
    public void A_failed_read_keeps_a_degraded_pool_degraded_and_a_full_pool_full()
    {
        var first = Start(1, 3);
        time.Advance(TimeSpan.FromMinutes(3));
        var degraded = Judge(Active(1), 3, first);

        Judge(Unreadable(), 3, degraded).Should().Be(degraded);
        Judge(Unreadable(), 3, new PoolReplicaWatch.Full()).Should().BeOfType<PoolReplicaWatch.Full>();
    }

    [Fact]
    public void A_failed_read_before_any_reading_leaves_the_pool_unobserved()
    {
        Judge(Unreadable(), 3, new PoolReplicaWatch.Unobserved()).Should().BeOfType<PoolReplicaWatch.Unobserved>();
    }

    [Fact]
    public void Raising_the_configured_count_above_the_active_silos_starts_a_stretch()
    {
        var full = Start(3, 3);

        Judge(Active(3), 4, full).Should().Be(new PoolReplicaWatch.ShortSince(time.GetUtcNow(), 3, 4));
    }

    [Fact]
    public void Lowering_the_configured_count_to_the_active_silos_ends_the_stretch()
    {
        var first = Start(1, 3);
        time.Advance(TimeSpan.FromMinutes(3));

        Judge(Active(1), 1, Judge(Active(1), 3, first)).Should().BeOfType<PoolReplicaWatch.Full>();
    }
}
