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
    public void Parse_ShouldDropAHostReservedKeyFromOperatorJson()
    {
        var config = TriggerConfiguration.Parse(
            $$"""{"deviceId":"cam-1","{{TriggerSyncRunner.ReservedTriggerIdKey}}":"deadbeefdeadbeefdeadbeefdeadbeef"}""");

        config.Should().NotContainKey(TriggerSyncRunner.ReservedTriggerIdKey,
            "a stored value for a host-reserved key must never survive the parse");
        config["deviceId"].Should().Be("cam-1", "dropping the reserved key must not disturb the rest");
    }

    [Fact]
    public void Parse_ShouldDropAHostReservedKeyRegardlessOfCasing()
    {
        var config = TriggerConfiguration.Parse(
            """{"__TRIGGERID":"deadbeef","__TriggerId":"cafebabe","deviceId":"cam-1"}""");

        config.Keys.Should().BeEquivalentTo(new[] { "deviceId" },
            "the reserved set is matched case-insensitively — a plugin reading config by an ordinal-ignore-case "
            + "lookup would otherwise find the operator's value");
    }

    [Fact]
    public void Parse_ShouldLeaveOtherUnderscoreKeysAlone()
    {
        var config = TriggerConfiguration.Parse("""{"__designNote":"keep me","event":"Sunrise"}""");

        config.Should().ContainKey("__designNote",
            "only the declared reserved SET is removed; blanket-stripping the prefix would silently delete "
            + "fields the trigger forms may already be storing");
    }

    [Fact]
    public void The_reserved_key_set_is_exactly_what_the_host_injects()
    {
        TriggerSyncRunner.HostReservedTriggerConfigKeys.Should().BeEquivalentTo(
            new[] { TriggerSyncRunner.ReservedTriggerIdKey },
            "a key the host injects but does not strip is a collision waiting to happen; a key it strips but "
            + "never injects silently deletes an operator's field");
        TriggerSyncRunner.ReservedTriggerIdKey.Should().Be("__triggerId");
    }
}
