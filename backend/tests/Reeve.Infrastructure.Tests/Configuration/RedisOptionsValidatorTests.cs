using AwesomeAssertions;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Tests.Configuration;

public sealed class RedisOptionsValidatorTests
{
    private static readonly RedisOptionsValidator Validator = new();
    private const string Endpoint = "redis:6379";

    [Fact]
    public void The_shipped_defaults_start_once_a_connection_string_is_set()
    {
        Validator.Validate(null, new RedisOptions { ConnectionString = Endpoint }).Failed.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_connection_string_is_refused_by_its_configuration_key(string connectionString)
    {
        var result = Validator.Validate(null, new RedisOptions { ConnectionString = connectionString });

        result.Failed.Should().BeTrue("production has no implicit localhost Redis to fall back on");
        result.FailureMessage.Should().Contain("Redis:ConnectionString");
    }

    [Fact]
    public void An_unset_connection_string_is_refused()
    {
        Validator.Validate(null, new RedisOptions()).Failed.Should().BeTrue(
            "an operator who never set the key must not boot against a Redis nobody named");
    }

    [Fact]
    public void A_connection_string_without_endpoints_is_refused_by_its_configuration_key()
    {
        var result = Validator.Validate(null, new RedisOptions { ConnectionString = "abortConnect=false" });

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Redis:ConnectionString");
    }
}
