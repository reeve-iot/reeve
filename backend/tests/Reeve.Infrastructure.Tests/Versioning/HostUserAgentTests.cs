using AwesomeAssertions;
using Reeve.Infrastructure.Versioning;
using Xunit;

namespace Reeve.Infrastructure.Tests.Versioning;

public sealed class HostUserAgentTests
{
    [Theory]
    [InlineData("1.0.0", "Reeve/1.0.0")]
    [InlineData("1.2.3+abc123", "Reeve/1.2.3")]
    [InlineData("1.0.0-rc.1+sha", "Reeve/1.0.0-rc.1")]
    public void Build_names_the_product_and_drops_build_metadata(string informationalVersion, string expected)
    {
        HostUserAgent.Build(informationalVersion).Should().Be(expected);
    }

    [Fact]
    public void Value_is_a_valid_product_header()
    {
        HostUserAgent.Value.Should().StartWith("Reeve/");
        System.Net.Http.Headers.ProductInfoHeaderValue.TryParse(HostUserAgent.Value, out _).Should().BeTrue();
    }
}
