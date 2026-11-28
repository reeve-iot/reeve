using System.Text.Json.Serialization;

namespace Reeve.Contracts.Devices;

[JsonConverter(typeof(JsonStringEnumConverter<SourceHealth>))]
public enum SourceHealth
{
    Online = 0,
    Degraded = 1,
    Offline = 2
}
