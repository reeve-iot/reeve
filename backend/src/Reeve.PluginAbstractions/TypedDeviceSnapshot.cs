using System.Text.Json;

namespace Reeve.PluginAbstractions;

public sealed record TypedDeviceSnapshot(
    Guid LogicalDeviceId,
    string SourceId,
    string DeviceType,
    bool Online,
    IReadOnlyDictionary<string, JsonElement> Properties,
    DateTimeOffset CapturedAtUtc);
