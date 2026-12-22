using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests;

public class TriggerConfigurationParsingTests
{
    [Fact]
    public void Parse_ShouldAcceptNumericOffsetMinutes()
    {
        var config = TriggerConfiguration.Parse("{\"event\":\"Sunrise\",\"offsetMinutes\":0}");

        config["event"].Should().Be("Sunrise");
        config["offsetMinutes"].Should().Be("0");
    }

    [Fact]
    public void Parse_ShouldPreserveNegativeAndStringValues()
    {
        var config = TriggerConfiguration.Parse("{\"event\":\"Sunset\",\"offsetMinutes\":-15}");

        config["event"].Should().Be("Sunset");
        config["offsetMinutes"].Should().Be("-15");
    }

    [Fact]
    public void Parse_ShouldNormalizeBooleansToStrings()
    {
        var config = TriggerConfiguration.Parse("{\"enabled\":true,\"verbose\":false}");

        config["enabled"].Should().Be("true");
        config["verbose"].Should().Be("false");
    }

    [Fact]
    public void Parse_ShouldSkipNullValues()
    {
        var config = TriggerConfiguration.Parse("{\"event\":\"Sunrise\",\"offsetMinutes\":null}");

        config.Should().ContainKey("event");
        config.Should().NotContainKey("offsetMinutes");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Parse_ShouldReturnEmpty_ForBlankInput(string? json)
    {
        TriggerConfiguration.Parse(json).Should().BeEmpty();
    }

    [Fact]
    public void Parse_ShouldLeaveUnderscoreKeysAlone()
    {
        var config = TriggerConfiguration.Parse("""{"__designNote":"keep me","event":"Sunrise"}""");

        config.Should().ContainKey("__designNote",
            "a key the trigger forms may already be storing is never deleted because of its prefix");
    }
}
