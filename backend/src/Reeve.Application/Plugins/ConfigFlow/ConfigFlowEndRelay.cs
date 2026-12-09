using System.Text.Json;
using Reeve.Application.Serialization;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Application.Plugins.ConfigFlow;

public static class ConfigFlowEndRelay
{
    public const string Kind = "configflow.end";

    public const string Done = "done";

    public const string Busy = "busy";

    public static string Write(ConfigFlowEndTarget target, ConfigFlowEndReason reason) =>
        JsonSerializer.Serialize(new ConfigFlowEndEnvelope(target, reason), ConfigFlowEndJsonContext.Default.ConfigFlowEndEnvelope);

    public static (ConfigFlowEndTarget Target, ConfigFlowEndReason Reason) Read(string payload)
    {
        var envelope = JsonSerializer.Deserialize(payload, ConfigFlowEndJsonContext.Default.ConfigFlowEndEnvelope)
            ?? throw new JsonException("Empty flow end envelope.");
        return (envelope.Target, envelope.Reason);
    }
}

internal sealed record ConfigFlowEndEnvelope(ConfigFlowEndTarget Target, ConfigFlowEndReason Reason);
