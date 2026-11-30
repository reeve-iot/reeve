using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Tests.Configuration;

public sealed class RedisStartupWaitValidatorTests
{
    private static ValidateOptionsResult Validate(int waitSeconds, int startupTimeoutSeconds) =>
        new RedisStartupWaitValidator(new OptionsWrapper<HostingOptions>(new HostingOptions { StartupTimeoutSeconds = startupTimeoutSeconds }))
            .Validate(null, new RedisOptions { ConnectionString = "redis:6379", StartupWaitSeconds = waitSeconds });

    [Fact]
    public void The_shipped_defaults_pass()
    {
        Validate(new RedisOptions().StartupWaitSeconds, new HostingOptions().StartupTimeoutSeconds).Failed.Should().BeFalse();
    }

    [Theory]
    [InlineData(290, 300)]
    [InlineData(600, 300)]
    [InlineData(90, 60)]
    public void A_wait_the_start_timeout_would_cut_short_is_refused_naming_both_keys(int wait, int timeout)
    {
        var result = Validate(wait, timeout);

        result.Failed.Should().BeTrue("the start timeout would end the wait with a bare cancellation");
        result.FailureMessage.Should().Contain("Redis:StartupWaitSeconds").And.Contain("Hosting:StartupTimeoutSeconds");
    }

    [Fact]
    public void A_raised_start_timeout_admits_a_longer_wait()
    {
        Validate(600, 900).Failed.Should().BeFalse();
    }
}
