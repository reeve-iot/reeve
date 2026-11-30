using AwesomeAssertions;
using Reeve.Infrastructure.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class ReplicaIdProgressTrackerTests
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(180);

    [Fact]
    public void The_same_nonce_is_not_a_foreign_progress_conflict()
    {
        var time = new ManualTimeProvider();
        var tracker = new ReplicaIdProgressTracker(time, Grace);

        var result = tracker.Observe([new ReplicaIdClaim("ours", 1)], "ours");

        result.ProgressingNonces.Should().ContainSingle().Which.Should().Be("ours");
        result.HasSustainedForeignProgress.Should().BeFalse();
    }

    [Fact]
    public void A_foreign_nonce_advancing_for_less_than_peer_grace_does_not_raise()
    {
        var time = new ManualTimeProvider();
        var tracker = new ReplicaIdProgressTracker(time, Grace);

        var result = Advance(tracker, time, "foreign", TimeSpan.FromSeconds(170));

        result.HasSustainedForeignProgress.Should().BeFalse();
    }

    [Fact]
    public void A_foreign_nonce_advancing_for_more_than_peer_grace_raises()
    {
        var time = new ManualTimeProvider();
        var tracker = new ReplicaIdProgressTracker(time, Grace);

        var result = Advance(tracker, time, "foreign", TimeSpan.FromSeconds(190));

        result.HasSustainedForeignProgress.Should().BeTrue();
    }

    [Fact]
    public void A_thirty_second_rolling_restart_overlap_never_raises()
    {
        var time = new ManualTimeProvider();
        var tracker = new ReplicaIdProgressTracker(time, Grace);
        for (var i = 0; i <= 3; i++)
        {
            tracker.Observe([new ReplicaIdClaim("foreign", i)]).HasSustainedForeignProgress.Should().BeFalse();
            time.Advance(TimeSpan.FromSeconds(10));
        }

        for (var i = 0; i <= 20; i++)
        {
            tracker.Observe([new ReplicaIdClaim("foreign", 3)]).HasSustainedForeignProgress.Should().BeFalse();
            time.Advance(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void A_process_never_raises_on_its_own_advancing_nonce()
    {
        var time = new ManualTimeProvider();
        var tracker = new ReplicaIdProgressTracker(time, Grace);
        for (var i = 0; i <= 20; i++)
        {
            tracker.Observe([new ReplicaIdClaim("ours", i)], "ours").HasSustainedForeignProgress.Should().BeFalse();
            time.Advance(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void A_claim_that_stalls_for_a_grace_and_resumes_needs_a_fresh_grace_of_progress_to_raise()
    {
        var time = new ManualTimeProvider();
        var tracker = new ReplicaIdProgressTracker(time, Grace);
        for (var i = 0; i <= 3; i++)
        {
            tracker.Observe([new ReplicaIdClaim("foreign", i)]).HasSustainedForeignProgress.Should().BeFalse();
            time.Advance(TimeSpan.FromSeconds(10));
        }

        for (var seconds = 40; seconds <= 220; seconds += 10)
        {
            tracker.Observe([new ReplicaIdClaim("foreign", 3)]).HasSustainedForeignProgress.Should().BeFalse();
            time.Advance(TimeSpan.FromSeconds(10));
        }

        for (var step = 0; step <= 19; step++)
        {
            var result = tracker.Observe([new ReplicaIdClaim("foreign", 4 + step)]);
            result.HasSustainedForeignProgress.Should().Be(step * 10 > 180, "step {0} is {1} s after the resume", step, step * 10);
            time.Advance(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void A_foreign_nonce_advancing_for_exactly_peer_grace_does_not_raise()
    {
        var time = new ManualTimeProvider();
        var tracker = new ReplicaIdProgressTracker(time, Grace);

        var result = Advance(tracker, time, "foreign", Grace);

        result.HasSustainedForeignProgress.Should().BeFalse();
    }

    [Fact]
    public void A_foreign_nonce_that_stops_advancing_stops_counting_as_live_after_peer_grace()
    {
        var time = new ManualTimeProvider();
        var tracker = new ReplicaIdProgressTracker(time, Grace);
        tracker.Observe([new ReplicaIdClaim("foreign", 1)]);
        time.Advance(TimeSpan.FromSeconds(10));
        tracker.Observe([new ReplicaIdClaim("foreign", 2)]);
        time.Advance(TimeSpan.FromSeconds(10));
        tracker.Observe([new ReplicaIdClaim("foreign", 3)]);

        time.Advance(Grace);
        var result = tracker.Observe([new ReplicaIdClaim("foreign", 3)]);

        result.ProgressingNonces.Should().BeEmpty();
        result.HasSustainedForeignProgress.Should().BeFalse();
    }

    [Theory]
    [InlineData(-600)]
    [InlineData(600)]
    public void Writer_clock_skew_does_not_change_progress_detection(int skewSeconds)
    {
        var time = new ManualTimeProvider();
        var tracker = new ReplicaIdProgressTracker(time, Grace);
        var skew = skewSeconds * 1000L;
        var result = tracker.Observe([new ReplicaIdClaim("foreign", skew)]);
        for (var i = 1; i <= 19; i++)
        {
            time.Advance(TimeSpan.FromSeconds(10));
            result = tracker.Observe([new ReplicaIdClaim("foreign", skew + i)]);
        }

        result.HasSustainedForeignProgress.Should().BeTrue();
    }

    [Fact]
    public void Both_processes_see_the_same_sustained_twin_progress()
    {
        var time = new ManualTimeProvider();
        var first = new ReplicaIdProgressTracker(time, Grace);
        var second = new ReplicaIdProgressTracker(time, Grace);
        ReplicaIdProgressSnapshot a = default!;
        ReplicaIdProgressSnapshot b = default!;
        for (var i = 0; i <= 19; i++)
        {
            a = first.Observe([new ReplicaIdClaim("a", i), new ReplicaIdClaim("b", i)], "a");
            b = second.Observe([new ReplicaIdClaim("a", i), new ReplicaIdClaim("b", i)], "b");
            time.Advance(TimeSpan.FromSeconds(10));
        }

        a.HasSustainedForeignProgress.Should().BeTrue();
        b.HasSustainedForeignProgress.Should().BeTrue();
    }

    private static ReplicaIdProgressSnapshot Advance(ReplicaIdProgressTracker tracker, ManualTimeProvider time,
        string nonce, TimeSpan duration)
    {
        var count = (int)(duration.TotalSeconds / 10);
        ReplicaIdProgressSnapshot result = default!;
        for (var i = 0; i <= count; i++)
        {
            result = tracker.Observe([new ReplicaIdClaim(nonce, i)]);
            time.Advance(TimeSpan.FromSeconds(10));
        }

        return result;
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => timestamp;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(timestamp);
        public void Advance(TimeSpan duration) => timestamp += duration.Ticks;
    }
}
