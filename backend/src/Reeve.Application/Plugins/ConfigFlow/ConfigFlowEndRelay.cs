using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Application.Plugins.ConfigFlow;

public static class ConfigFlowEndRelay
{
    public const string Kind = "configflow.end";

    public const string Done = "done";

    public const string Busy = "busy";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Write(ConfigFlowEndTarget target, ConfigFlowEndReason reason) =>
        JsonSerializer.Serialize(new Envelope(target, reason), Options);

    public static (ConfigFlowEndTarget Target, ConfigFlowEndReason Reason) Read(string payload)
    {
        var envelope = JsonSerializer.Deserialize<Envelope>(payload, Options)
            ?? throw new JsonException("Empty flow end envelope.");
        return (envelope.Target, envelope.Reason);
    }

    private sealed record Envelope(ConfigFlowEndTarget Target, ConfigFlowEndReason Reason);
}
