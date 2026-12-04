using System.Text;
using Reeve.PluginAbstractions.Alerts;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class AlertTargets
{
    public const string Activate = "plugin.alert.activate";
    public const string Deliver = "plugin.alert.deliver";
}

public sealed record AlertActivateRequest(string SubscriberType);

public sealed record AlertDeliveryRequest(RepairsIssueRaisedEvent Alert)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("IssueId = ").Append(Alert.IssueId)
            .Append(", Code = ").Append(Alert.Code);
        return true;
    }
}
