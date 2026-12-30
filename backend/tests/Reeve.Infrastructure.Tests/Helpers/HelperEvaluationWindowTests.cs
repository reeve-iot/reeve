using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperEvaluationWindowTests
{
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static readonly DateTimeOffset Late = new(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid Kitchen = Guid.NewGuid();
    private static readonly Guid Hall = Guid.NewGuid();

    private readonly FakeTimeProvider time = new();
    private readonly HelperEvaluationWindow window;

    public HelperEvaluationWindowTests() => window = new HelperEvaluationWindow(time);

    [Fact]
    public void Nothing_waits_without_a_request() => window.Wait.Should().BeNull();

    [Fact]
    public void The_first_request_starts_at_once()
    {
        window.Request();

        window.Wait.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void A_pass_answers_every_request_made_before_it()
    {
        window.Request();
        window.Request();
        window.Start();
        window.End(Debounce);

        window.Wait.Should().BeNull();
    }

    [Fact]
    public void A_request_within_the_window_waits_for_its_end()
    {
        Evaluate();
        time.Advance(Second);

        window.Request();
        window.Request();

        window.Wait.Should().Be(Debounce - Second);
        time.Advance(Debounce);
        window.Wait.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void A_request_during_a_pass_waits_for_the_pass_and_for_the_window_it_opened()
    {
        window.Request();
        window.Start();

        window.Request();
        window.Wait.Should().BeNull();
        time.Advance(Second);
        window.End(Debounce);

        window.Wait.Should().Be(Debounce - Second);
    }

    [Fact]
    public void Each_pass_opens_a_window_of_its_own()
    {
        Evaluate();
        time.Advance(Debounce);
        Evaluate();

        window.Request();

        window.Wait.Should().Be(Debounce);
    }

    [Fact]
    public void A_failed_pass_keeps_the_request_made_during_it_and_the_known_debounce()
    {
        Evaluate();
        time.Advance(Debounce);
        window.Request();
        window.Start();
        window.Request();

        window.End();

        window.Wait.Should().Be(Debounce);
    }

    [Fact]
    public void A_wall_clock_that_is_set_back_does_not_lengthen_the_window()
    {
        var clock = new SettableWallClock { Wall = time.GetUtcNow() };
        var onWallClock = new HelperEvaluationWindow(clock);
        onWallClock.Request();
        onWallClock.Start();
        onWallClock.End(Debounce);
        onWallClock.Request();

        clock.Wall -= TimeSpan.FromHours(1);

        onWallClock.Wait.Should().Be(Debounce);
    }

    [Fact]
    public void A_pass_carries_the_oldest_late_report_it_answers_and_the_next_one_does_not()
    {
        window.Request(Kitchen, Late);
        window.Request();
        window.Request(Hall, Late - Second);

        window.Start();

        window.LateReportAtUtc().Should().Be(Late - Second);
        window.End(Debounce);
        window.LateReportAtUtc().Should().BeNull();
        Evaluate();
        window.LateReportAtUtc().Should().BeNull();
    }

    [Fact]
    public void A_late_report_that_the_same_device_has_followed_with_a_fresh_one_no_longer_counts()
    {
        window.Request(Kitchen, Late);
        window.Request(Kitchen);

        window.Start();

        window.LateReportAtUtc().Should().BeNull();
    }

    [Fact]
    public void A_fresh_report_of_another_device_leaves_a_late_one_as_it_is()
    {
        window.Request(Kitchen, Late);
        window.Request(Hall);

        window.Start();

        window.LateReportAtUtc().Should().Be(Late);
    }

    [Fact]
    public void A_late_report_does_not_count_for_a_pass_that_has_read_a_fresh_value_of_its_device()
    {
        window.Request(Kitchen, Late);
        window.Request(Hall, Late - Second);

        window.Start();

        window.LateReportAtUtc(new HashSet<Guid> { Hall }).Should().Be(Late);
        window.LateReportAtUtc(new HashSet<Guid> { Kitchen, Hall }).Should().BeNull();
    }

    [Fact]
    public void A_late_report_during_a_pass_counts_for_it_and_for_the_next_one()
    {
        window.Request();
        window.Start();

        window.Request(Kitchen, Late);

        window.LateReportAtUtc().Should().Be(Late);
        window.End(Debounce);
        window.Start();
        window.LateReportAtUtc().Should().Be(Late);
    }

    [Fact]
    public void A_failed_pass_leaves_its_late_report_to_the_next_one()
    {
        window.Request(Kitchen, Late);
        window.Start();

        window.End();
        window.Request();
        window.Start();

        window.LateReportAtUtc().Should().Be(Late);
    }

    private void Evaluate()
    {
        window.Request();
        window.Start();
        window.End(Debounce);
    }

    private sealed class SettableWallClock : TimeProvider
    {
        public DateTimeOffset Wall { get; set; }

        public override DateTimeOffset GetUtcNow() => Wall;

        public override long GetTimestamp() => 0;
    }
}
