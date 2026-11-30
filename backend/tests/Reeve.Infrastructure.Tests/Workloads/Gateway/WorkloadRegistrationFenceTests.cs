using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

public sealed class WorkloadRegistrationFenceTests
{
    private static readonly TimeSpan MaxHold = TimeSpan.FromMinutes(2);

    [Fact]
    public void An_instance_nobody_fenced_is_not_fenced()
    {
        var fence = new WorkloadRegistrationFence(new ManualClock());

        fence.IsFenced(Guid.NewGuid(), out var reason).Should().BeFalse();
        reason.Should().BeNull();
    }

    [Fact]
    public void A_held_instance_is_fenced_with_the_reason_given()
    {
        var fence = new WorkloadRegistrationFence(new ManualClock());
        var instance = Guid.NewGuid();

        using var hold = fence.Hold([instance], "reloading matter 3.9.0", MaxHold);

        fence.IsFenced(instance, out var reason).Should().BeTrue();
        reason.Should().Be("reloading matter 3.9.0");
    }

    [Fact]
    public void Releasing_the_hold_lifts_the_fence()
    {
        var fence = new WorkloadRegistrationFence(new ManualClock());
        var instance = Guid.NewGuid();

        fence.Hold([instance], "reloading", MaxHold).Dispose();

        fence.IsFenced(instance, out _).Should().BeFalse();
    }

    [Fact]
    public void A_fence_stands_up_to_its_deadline_and_not_on_it()
    {
        var clock = new ManualClock();
        var fence = new WorkloadRegistrationFence(clock);
        var instance = Guid.NewGuid();

        var hold = fence.Hold([instance], "reloading", MaxHold);

        clock.Advance(MaxHold - TimeSpan.FromTicks(1));
        fence.IsFenced(instance, out _).Should().BeTrue();
        hold.Expired.Should().BeFalse();

        clock.Advance(TimeSpan.FromTicks(1));
        fence.IsFenced(instance, out _).Should().BeFalse();
        hold.Expired.Should().BeTrue();
    }

    [Fact]
    public void An_expiring_hold_does_not_lift_a_fence_another_hold_still_stands_behind()
    {
        var clock = new ManualClock();
        var fence = new WorkloadRegistrationFence(clock);
        var instance = Guid.NewGuid();

        _ = fence.Hold([instance], "the reload that wedged", MaxHold);
        clock.Advance(MaxHold - TimeSpan.FromSeconds(1));
        using var fresh = fence.Hold([instance], "the reload that followed", MaxHold);
        clock.Advance(TimeSpan.FromSeconds(2));

        fence.IsFenced(instance, out var reason).Should().BeTrue();
        reason.Should().Be("the reload that followed");
    }

    [Fact]
    public void A_stale_hold_disposed_late_does_not_lift_the_fence_a_newer_one_took()
    {
        var fence = new WorkloadRegistrationFence(new ManualClock());
        var instance = Guid.NewGuid();

        var first = fence.Hold([instance], "first reload", MaxHold);
        using var second = fence.Hold([instance], "second reload", MaxHold);
        first.Dispose();

        fence.IsFenced(instance, out var reason).Should().BeTrue();
        reason.Should().Be("second reload");
    }

    [Fact]
    public void A_newer_hold_disposed_first_does_not_lift_the_fence_an_older_one_still_holds()
    {
        var fence = new WorkloadRegistrationFence(new ManualClock());
        var instance = Guid.NewGuid();

        using var first = fence.Hold([instance], "first reload", MaxHold);
        var second = fence.Hold([instance], "second reload", MaxHold);
        second.Dispose();

        fence.IsFenced(instance, out var reason).Should().BeTrue();
        reason.Should().Be("first reload");
    }

    [Fact]
    public void Disposing_a_hold_twice_releases_it_once()
    {
        var fence = new WorkloadRegistrationFence(new ManualClock());
        var instance = Guid.NewGuid();

        var first = fence.Hold([instance], "first reload", MaxHold);
        first.Dispose();
        using var second = fence.Hold([instance], "second reload", MaxHold);
        first.Dispose();

        fence.IsFenced(instance, out _).Should().BeTrue();
    }

    [Fact]
    public void Every_instance_of_one_hold_is_fenced_and_nothing_else_is()
    {
        var fence = new WorkloadRegistrationFence(new ManualClock());
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var unrelated = Guid.NewGuid();

        var hold = fence.Hold([first, second], "reloading", MaxHold);
        fence.IsFenced(first, out _).Should().BeTrue();
        fence.IsFenced(second, out _).Should().BeTrue();
        fence.IsFenced(unrelated, out _).Should().BeFalse();

        hold.Dispose();

        fence.IsFenced(first, out _).Should().BeFalse();
        fence.IsFenced(second, out _).Should().BeFalse();
    }

    [Fact]
    public void A_hold_with_no_reason_is_refused()
    {
        var fence = new WorkloadRegistrationFence(new ManualClock());

        fence.Invoking(f => f.Hold([Guid.NewGuid()], "  ", MaxHold)).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_hold_with_no_deadline_is_refused()
    {
        var fence = new WorkloadRegistrationFence(new ManualClock());

        fence.Invoking(f => f.Hold([Guid.NewGuid()], "reloading", TimeSpan.Zero))
            .Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void A_clock_correction_does_not_lift_a_fence_over_a_reload_that_is_still_running()
    {
        var clock = new ManualClock();
        var fence = new WorkloadRegistrationFence(clock);
        var instance = Guid.NewGuid();

        using var hold = fence.Hold([instance], "reloading", MaxHold);
        clock.StepWallClock(TimeSpan.FromHours(1));

        fence.IsFenced(instance, out _).Should().BeTrue();
        hold.Expired.Should().BeFalse();
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;
        private DateTimeOffset wall = new(2026, 9, 21, 21, 26, 6, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => ticks;

        public override DateTimeOffset GetUtcNow() => wall.AddTicks(ticks);

        public void Advance(TimeSpan by) => ticks += by.Ticks;

        public void StepWallClock(TimeSpan by) => wall += by;
    }
}
