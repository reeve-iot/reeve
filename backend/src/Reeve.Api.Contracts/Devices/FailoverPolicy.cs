using System.Text.Json.Serialization;

namespace Reeve.Contracts.Devices;

[JsonConverter(typeof(JsonStringEnumConverter<FailoverPolicy>))]
public enum FailoverPolicy
{
    PreferPrimary = 0,
    Sticky = 1
}
