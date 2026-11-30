using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class BiometricResumeLockTests
{
    [Fact]
    public void A_resume_without_a_recorded_background_trip_is_not_due()
    {
        var clock = new FakeTimeProvider();
        var resumeLock = new BiometricResumeLock(clock);

        resumeLock.ConsumeResumeIsDue().Should().BeFalse();
    }

    [Fact]
    public void A_resume_shorter_than_the_interval_is_not_due()
    {
        var clock = new FakeTimeProvider();
        var resumeLock = new BiometricResumeLock(clock);

        resumeLock.Backgrounded();
        clock.Advance(BiometricResumeLock.AwayInterval - TimeSpan.FromSeconds(1));

        resumeLock.ConsumeResumeIsDue().Should().BeFalse();
    }

    [Fact]
    public void A_resume_after_the_interval_is_due_once()
    {
        var clock = new FakeTimeProvider();
        var resumeLock = new BiometricResumeLock(clock);

        resumeLock.Backgrounded();
        clock.Advance(BiometricResumeLock.AwayInterval);

        resumeLock.ConsumeResumeIsDue().Should().BeTrue();
        resumeLock.ConsumeResumeIsDue().Should().BeFalse();
    }

    [Fact]
    public void A_repeated_background_signal_keeps_the_first_time_away()
    {
        var clock = new FakeTimeProvider();
        var resumeLock = new BiometricResumeLock(clock);

        resumeLock.Backgrounded();
        clock.Advance(BiometricResumeLock.AwayInterval - TimeSpan.FromSeconds(1));
        resumeLock.Backgrounded();
        clock.Advance(TimeSpan.FromSeconds(1));

        resumeLock.ConsumeResumeIsDue().Should().BeTrue();
    }

    [Fact]
    public void A_short_trip_after_a_resume_starts_the_interval_again()
    {
        var clock = new FakeTimeProvider();
        var resumeLock = new BiometricResumeLock(clock);

        resumeLock.Backgrounded();
        clock.Advance(BiometricResumeLock.AwayInterval - TimeSpan.FromSeconds(1));
        resumeLock.ConsumeResumeIsDue().Should().BeFalse();

        resumeLock.Backgrounded();
        clock.Advance(TimeSpan.FromSeconds(2));

        resumeLock.ConsumeResumeIsDue().Should().BeFalse();
    }
}
