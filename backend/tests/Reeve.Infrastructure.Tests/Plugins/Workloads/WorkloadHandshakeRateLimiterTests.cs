using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class WorkloadHandshakeRateLimiterTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);
    private const string Source = "203.0.113.7";

    private static WorkloadGatewayOptions Options(int permits, int windowSeconds = 60) =>
        new() { HandshakeRateLimitPermits = permits, HandshakeRateLimitWindowSeconds = windowSeconds };

    private static WorkloadHandshakeRateLimiter NewLimiter(WorkloadGatewayOptions options, StepClock clock) =>
        new(clock, Microsoft.Extensions.Options.Options.Create(options), NullLogger<WorkloadHandshakeRateLimiter>.Instance);

    [Fact]
    public async Task Many_successful_handshakes_from_one_source_do_not_exhaust_the_bucket()
    {
        var clock = new StepClock(Now);
        var limiter = NewLimiter(Options(permits: 20), clock);

        for (var i = 0; i < 30; i++)
        {
            (await limiter.TryAcquireAsync(Source)).Should().BeTrue($"successful handshake #{i + 1} must be allowed");
            await limiter.ReleaseAsync(Source);
        }

        (await limiter.TryAcquireAsync(Source)).Should().BeTrue("successes were refunded, so the bucket still has room");
    }

    [Fact]
    public async Task Repeated_failed_handshakes_still_exhaust_the_bucket_and_lock_out()
    {
        var clock = new StepClock(Now);
        var limiter = NewLimiter(Options(permits: 3), clock);

        (await limiter.TryAcquireAsync(Source)).Should().BeTrue();
        (await limiter.TryAcquireAsync(Source)).Should().BeTrue();
        (await limiter.TryAcquireAsync(Source)).Should().BeTrue();
        (await limiter.TryAcquireAsync(Source)).Should().BeFalse("a 4th failed attempt exceeds the 3-permit budget");
    }

    [Fact]
    public async Task Only_the_first_refusal_of_a_window_is_reported_as_the_first()
    {
        var clock = new StepClock(Now);
        var limiter = NewLimiter(Options(permits: 2), clock);

        (await limiter.AcquireAsync(Source)).Should().Be(HandshakeVerdict.Admitted);
        (await limiter.AcquireAsync(Source)).Should().Be(HandshakeVerdict.Admitted);
        (await limiter.AcquireAsync(Source)).Should().Be(HandshakeVerdict.FirstRefusal);
        (await limiter.AcquireAsync(Source)).Should().Be(HandshakeVerdict.Refused);
        (await limiter.AcquireAsync(Source)).Should().Be(HandshakeVerdict.Refused);
    }

    [Fact]
    public async Task The_first_refusal_is_reported_again_in_the_next_window_and_per_source()
    {
        var clock = new StepClock(Now);
        var limiter = NewLimiter(Options(permits: 1, windowSeconds: 60), clock);
        await limiter.AcquireAsync(Source);
        (await limiter.AcquireAsync(Source)).Should().Be(HandshakeVerdict.FirstRefusal);
        await limiter.AcquireAsync("203.0.113.8");
        (await limiter.AcquireAsync("203.0.113.8")).Should().Be(HandshakeVerdict.FirstRefusal);

        clock.Set(Now.AddSeconds(61));

        (await limiter.AcquireAsync(Source)).Should().Be(HandshakeVerdict.Admitted);
        (await limiter.AcquireAsync(Source)).Should().Be(HandshakeVerdict.FirstRefusal);
        (await limiter.AcquireAsync(Source)).Should().Be(HandshakeVerdict.Refused);
    }

    [Fact]
    public async Task The_existing_answer_of_the_limiter_is_unchanged_by_the_verdict()
    {
        var clock = new StepClock(Now);
        var limiter = NewLimiter(Options(permits: 1), clock);

        (await limiter.TryAcquireAsync(Source)).Should().BeTrue();
        (await limiter.TryAcquireAsync(Source)).Should().BeFalse();
        (await limiter.TryAcquireAsync(Source)).Should().BeFalse();
    }

    [Fact]
    public async Task A_mix_of_successes_and_failures_only_the_failures_accumulate()
    {
        var clock = new StepClock(Now);
        var limiter = NewLimiter(Options(permits: 4), clock);

        (await limiter.TryAcquireAsync(Source)).Should().BeTrue();
        (await limiter.TryAcquireAsync(Source)).Should().BeTrue();
        (await limiter.TryAcquireAsync(Source)).Should().BeTrue();

        for (var i = 0; i < 10; i++)
        {
            (await limiter.TryAcquireAsync(Source)).Should().BeTrue();
            await limiter.ReleaseAsync(Source);
        }

        (await limiter.TryAcquireAsync(Source)).Should().BeTrue("effective load is 3 (the successes were refunded), so a 4th failure fits the 4-permit budget");
        (await limiter.TryAcquireAsync(Source)).Should().BeFalse("a 5th failed attempt exceeds the 4-permit budget");
    }

    [Fact]
    public async Task The_window_rolls_and_clears_accumulated_failures()
    {
        var clock = new StepClock(Now);
        var limiter = NewLimiter(Options(permits: 2, windowSeconds: 60), clock);

        (await limiter.TryAcquireAsync(Source)).Should().BeTrue();
        (await limiter.TryAcquireAsync(Source)).Should().BeTrue();
        (await limiter.TryAcquireAsync(Source)).Should().BeFalse("budget exhausted within the window");

        clock.Set(Now.AddSeconds(61));
        (await limiter.TryAcquireAsync(Source)).Should().BeTrue("a fresh window resets the failure count");
    }

    [Fact]
    public async Task Release_of_an_unknown_source_is_a_safe_noop()
    {
        var clock = new StepClock(Now);
        var limiter = NewLimiter(Options(permits: 5), clock);

        var release = async () => await limiter.ReleaseAsync("never-acquired");
        await release.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Full_table_evicts_soonest_expiring_source_and_admits_a_new_source()
    {
        var clock = new StepClock(Now);
        var limiter = NewLimiter(Options(permits: 1), clock);
        for (var i = 0; i < WorkloadHandshakeRateLimiter.MaxTrackedSources; i++)
            (await limiter.TryAcquireAsync($"source-{i}")).Should().BeTrue();
        clock.Set(Now.AddSeconds(1));
        await limiter.ReleaseAsync("source-0");
        (await limiter.TryAcquireAsync("source-0")).Should().BeTrue("a successful handshake replaces its window at the later time");
        (await limiter.TryAcquireAsync("overflow-source")).Should().BeTrue();
        limiter.TrackedSourceCount.Should().Be(WorkloadHandshakeRateLimiter.MaxTrackedSources);
        (await limiter.TryAcquireAsync("overflow-source")).Should().BeFalse("an admitted source retains its active window");
        (await limiter.TryAcquireAsync("source-0")).Should().BeFalse("the later-expiring window remains tracked");
        (await limiter.TryAcquireAsync("source-1")).Should().BeTrue("the earliest expiry was evicted");
    }

    [Fact]
    public async Task One_hundred_thousand_distinct_sources_keep_the_live_table_bounded_and_expiry_is_evicted()
    {
        var clock = new StepClock(Now);
        var limiter = NewLimiter(Options(permits: 2), clock);
        for (var i = 0; i < 100_000; i++)
        {
            if (i == 50_000) clock.Set(Now.AddSeconds(61));
            (await limiter.TryAcquireAsync($"source-{i}")).Should().BeTrue();
            limiter.TrackedSourceCount.Should().BeLessThanOrEqualTo(WorkloadHandshakeRateLimiter.MaxTrackedSources);
        }
        limiter.TrackedSourceCount.Should().Be(WorkloadHandshakeRateLimiter.MaxTrackedSources);
    }

    [Fact]
    public async Task Advancing_the_clock_evicts_all_expired_windows_before_admitting_a_new_source()
    {
        var clock = new StepClock(Now);
        var limiter = NewLimiter(Options(permits: 1), clock);
        for (var i = 0; i < WorkloadHandshakeRateLimiter.MaxTrackedSources; i++)
            (await limiter.TryAcquireAsync($"source-{i}")).Should().BeTrue();

        clock.Set(Now.AddSeconds(61));
        (await limiter.TryAcquireAsync("legitimate-source")).Should().BeTrue();
        limiter.TrackedSourceCount.Should().Be(1, "expired windows must be removed from the expiry queue and map");
    }

    [Fact]
    public async Task Successful_handshake_removes_its_window_and_ipv6_is_partitioned_by_64()
    {
        var limiter = NewLimiter(Options(permits: 1), new StepClock(Now));
        (await limiter.TryAcquireAsync("2001:db8:1:2::1")).Should().BeTrue();
        await limiter.ReleaseAsync("2001:db8:1:2::1");
        limiter.TrackedSourceCount.Should().Be(0);
        (await limiter.TryAcquireAsync("2001:db8:1:2::2")).Should().BeTrue();
        (await limiter.TryAcquireAsync("2001:db8:1:2::3")).Should().BeFalse();
    }

    [Fact]
    public async Task Mapped_ipv4_peers_have_separate_windows_and_loopback_is_not_the_ipv4_bucket()
    {
        var limiter = NewLimiter(Options(permits: 1), new StepClock(Now));
        (await limiter.TryAcquireAsync("::ffff:10.0.0.1")).Should().BeTrue();
        (await limiter.TryAcquireAsync("::ffff:10.0.0.2")).Should().BeTrue();
        (await limiter.TryAcquireAsync("::1")).Should().BeTrue();
        (await limiter.TryAcquireAsync("10.0.0.1")).Should().BeFalse("mapped and native spellings share ClientAddressKey");
    }

    [Fact]
    public async Task One_ipv4_source_flood_does_not_consume_another_sources_window()
    {
        var limiter = NewLimiter(Options(permits: 1), new StepClock(Now));
        for (var i = 0; i < 21; i++)
            await limiter.TryAcquireAsync("::ffff:10.0.0.1");
        (await limiter.TryAcquireAsync("::ffff:10.0.0.2")).Should().BeTrue();
    }

    [Fact]
    public async Task Window_expires_at_the_exact_boundary()
    {
        var clock = new StepClock(Now);
        var limiter = NewLimiter(Options(permits: 1), clock);
        (await limiter.TryAcquireAsync(Source)).Should().BeTrue();
        (await limiter.TryAcquireAsync(Source)).Should().BeFalse();
        clock.Set(Now.AddSeconds(60));
        (await limiter.TryAcquireAsync(Source)).Should().BeTrue();
    }

    [Fact]
    public async Task IPv6_addresses_in_the_same_client_prefix_share_a_window()
    {
        var limiter = NewLimiter(Options(permits: 1), new StepClock(Now));
        (await limiter.TryAcquireAsync("2001:db8:1:2::1")).Should().BeTrue();
        (await limiter.TryAcquireAsync("2001:db8:1:2:ffff:ffff:ffff:fffe")).Should().BeFalse();
    }

    private sealed class StepClock(DateTimeOffset now) : ISystemClock, IWorkloadClock
    {
        private DateTimeOffset _now = now;
        public DateTimeOffset UtcNow => _now;
        public void Set(DateTimeOffset value) => _now = value;
    }
}
