using AwesomeAssertions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class AlertWireTests
{
    private const string Text = "recognisable-alert-text-5d1b";

    [Fact]
    public void The_delivery_request_prints_no_message_and_no_fix_hint()
    {
        var issue = Guid.NewGuid();
        var request = new AlertDeliveryRequest(new RepairsIssueRaisedEvent(issue, Guid.NewGuid(), "device.offline", "Error", Text, Text + "-hint", "flow", DateTimeOffset.UnixEpoch));

        var printed = request.ToString();

        printed.Should().NotContain(Text).And.Contain(issue.ToString()).And.Contain("device.offline");
    }
}
