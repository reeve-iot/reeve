using AwesomeAssertions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authentication.Sessions;

namespace Reeve.Infrastructure.Tests.Authentication.Sessions;

public sealed class SessionOptionsValidatorTests
{
    private static readonly SessionOptionsValidator Validator = new();
    private static readonly int MinutesPerDay = (int)TimeSpan.FromDays(1).TotalMinutes;

    [Fact]
    public void The_shipped_defaults_start()
    {
        Validator.Validate(null, new SessionOptions()).Failed.Should().BeFalse();
    }

    [Fact]
    public void An_interval_that_reaches_the_session_lifetime_is_refused_by_its_configuration_key()
    {
        var result = Validator.Validate(null, new SessionOptions { LifetimeDays = 1, SlideIntervalMinutes = MinutesPerDay });

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Sessions:SlideIntervalMinutes");
    }

    [Fact]
    public void An_interval_just_below_the_session_lifetime_starts()
    {
        Validator.Validate(null, new SessionOptions { LifetimeDays = 1, SlideIntervalMinutes = MinutesPerDay - 1 })
            .Failed.Should().BeFalse();
    }

    [Fact]
    public void An_interval_that_reaches_the_cookie_lifetime_is_refused_even_under_a_longer_session_lifetime()
    {
        var cookieLifetime = SessionCookieAuthenticationHandler.CookieLifetime;

        Validator.Validate(null, new SessionOptions
        {
            LifetimeDays = (int)cookieLifetime.TotalDays + 60,
            SlideIntervalMinutes = (int)cookieLifetime.TotalMinutes,
        }).Failed.Should().BeTrue("the browser would drop the cookie before the next slide re-issued it");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void A_non_positive_interval_is_refused(int minutes)
    {
        Validator.Validate(null, new SessionOptions { SlideIntervalMinutes = minutes }).Failed.Should().BeTrue();
    }
}
