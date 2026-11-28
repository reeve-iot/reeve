using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Mobile.Core.Devices;

public sealed record MapFramePerson(
    string DeviceId,
    string UserId,
    string Initial,
    string Name,
    string? DeviceLabel,
    double Latitude,
    double Longitude,
    bool IsHome);

public sealed record MapFrame(
    double HomeLatitude,
    double HomeLongitude,
    double HomeRadiusMetres,
    IReadOnlyList<MapFramePerson> People)
{
    private static readonly JsonSerializerOptions BridgeOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static string Serialise(MapFrame frame) => JsonSerializer.Serialize(frame, BridgeOptions);

    public static string EncodeForBridge(MapFrame frame)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(Serialise(frame)));
}
