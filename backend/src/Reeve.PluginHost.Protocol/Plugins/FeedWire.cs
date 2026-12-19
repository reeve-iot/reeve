using System.Text.Json;

namespace Reeve.PluginHost.Protocol.Plugins;

public sealed record StateSnapshotWire(
    Guid LogicalDeviceId,
    string SourceId,
    string? StateJson,
    DateTimeOffset CapturedAtUtc,
    DateTimeOffset? SourceTimestampUtc,
    IReadOnlyDictionary<string, string?>? CanonicalState);

public sealed record TypedSnapshotWire(
    Guid LogicalDeviceId,
    string SourceId,
    string DeviceType,
    bool Online,
    IReadOnlyDictionary<string, JsonElement> Properties,
    DateTimeOffset CapturedAtUtc,
    Guid StampSourceId,
    long Version);
