using System.Text;
using System.Text.Json;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class TriggerTargets
{
    public const string Arm = "plugin.trigger.arm";
    public const string Stop = "plugin.trigger.stop";
}

public static class TriggerHostTargets
{
    public const string Fire = "host.trigger.fire";
}

public sealed record TriggerArmRequest(string TriggerTypeId, Guid OwnerUserId, IReadOnlyDictionary<string, string> Config)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("TriggerTypeId = ").Append(TriggerTypeId)
            .Append(", OwnerUserId = ").Append(OwnerUserId)
            .Append(", Config = [").Append(string.Join(", ", Config.Keys)).Append(']');
        return true;
    }
}

public sealed record TriggerFireRequest(Guid SubjectId, string? FireKey, IReadOnlyDictionary<string, JsonElement>? Payload)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("SubjectId = ").Append(SubjectId)
            .Append(", FireKey = ").Append(FireKey is null ? "null" : "***")
            .Append(", Payload = ").Append(Payload is null ? "null" : "[" + string.Join(", ", Payload.Keys) + "]");
        return true;
    }
}
