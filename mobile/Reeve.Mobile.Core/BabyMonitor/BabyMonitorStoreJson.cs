using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Mobile.Core.BabyMonitor;

public static class BabyMonitorStoreJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };
}
