using AwesomeAssertions;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Tests.Configuration;

public sealed class ReeveRedisConfigurationTests
{
    [Fact]
    public void Parsed_options_disable_exception_details_and_preserve_connection_settings()
    {
        var options = ReeveRedisConfiguration.Parse(
            "redis.example:6380,password=secret,abortConnect=false,connectTimeout=3210,syncTimeout=4567");

        options.IncludeDetailInExceptions.Should().BeFalse();
        options.IncludePerformanceCountersInExceptions.Should().BeFalse();
        options.EndPoints.Should().ContainSingle()
            .Which.Should().BeOfType<System.Net.DnsEndPoint>().Which.Port.Should().Be(6380);
        options.Password.Should().Be("secret");
        options.AbortOnConnectFail.Should().BeFalse();
        options.ConnectTimeout.Should().Be(3210);
        options.SyncTimeout.Should().Be(4567);
    }

}
