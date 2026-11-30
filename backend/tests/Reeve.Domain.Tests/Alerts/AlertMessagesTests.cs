using AwesomeAssertions;
using Reeve.Domain.Alerts;
using Xunit;

namespace Reeve.Domain.Tests.Alerts;

public sealed class AlertMessagesTests
{
    [Fact]
    public void A_value_that_spells_another_placeholder_is_written_as_it_is()
    {
        var message = AlertMessages.Fill("Automation '{name}' was disabled: {reason}.",
            new Dictionary<string, string> { ["name"] = "{reason} at {n}", ["reason"] = "a device it uses changed" });

        message.Should().Be("Automation '{reason} at {n}' was disabled: a device it uses changed.");
    }

    [Fact]
    public void A_placeholder_without_a_value_is_left_in_the_template()
    {
        AlertMessages.Fill("{device}: {n} objects", new Dictionary<string, string> { ["n"] = "2" })
            .Should().Be("{device}: 2 objects");
    }
}
