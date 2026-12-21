using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;

namespace Reeve.Api.E2E.Tests;

public sealed class TestableSystemClockTests
{
    private static readonly DateTimeOffset Start = new(2031, 3, 4, 5, 6, 7, TimeSpan.Zero);
    private static readonly DateTimeOffset Elsewhere = new(2028, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private readonly FakeTimeProvider _time = new(Start);
    private readonly TestableSystemClock _clock;

    public TestableSystemClockTests() => _clock = new TestableSystemClock(_time);

    [Fact]
    public void The_clock_follows_the_time_provider_by_default()
    {
        _time.Advance(Minute);

        _clock.UtcNow.Should().Be(Start + Minute);
    }

    [Fact]
    public void A_set_instant_stands_still()
    {
        _clock.SetNow(Elsewhere);
        _time.Advance(Minute);

        _clock.UtcNow.Should().Be(Elsewhere);
    }

    [Fact]
    public void Advancing_stands_still_at_the_current_answer_plus_the_duration()
    {
        _time.Advance(Minute);
        _clock.AdvanceTime(TimeSpan.FromHours(2));
        _time.Advance(Minute);

        _clock.UtcNow.Should().Be(Start + Minute + TimeSpan.FromHours(2));
    }

    [Fact]
    public void Resetting_makes_the_clock_follow_the_time_provider_again()
    {
        _clock.SetNow(Elsewhere);
        _clock.Reset();
        _time.Advance(Minute);

        _clock.UtcNow.Should().Be(Start + Minute);
    }
}
