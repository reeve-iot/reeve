using System.Text.Json.Serialization;

namespace Reeve.Contracts.Devices;

[JsonConverter(typeof(JsonStringEnumConverter<MergeMatchKind>))]
public enum MergeMatchKind
{
    Ieee = 0,
    Mac = 1,
    Ip = 2,
    /// <summary>Two devices with near-identical normalised FriendlyNames.</summary>
    Name = 3
}
