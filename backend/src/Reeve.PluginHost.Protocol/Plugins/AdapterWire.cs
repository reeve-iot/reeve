using System.Text;
using System.Text.Json;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class AdapterTargets
{
    public const string Discovered = "plugin.adapter.discovered";
    public const string State = "plugin.adapter.state";
    public const string DataFrame = "plugin.adapter.data-frame";
}

public sealed record AdapterMessageRequest(Guid InstanceId, JsonElement Message)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("InstanceId = ").Append(InstanceId);
        return true;
    }
}

public sealed record AdapterDataFrameRequest(Guid InstanceId, string DataKind, string PayloadJson)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("InstanceId = ").Append(InstanceId)
            .Append(", DataKind = ").Append(DataKind)
            .Append(", PayloadLength = ").Append(PayloadJson.Length);
        return true;
    }
}
