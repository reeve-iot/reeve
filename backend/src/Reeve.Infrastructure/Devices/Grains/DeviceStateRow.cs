namespace Reeve.Infrastructure.Devices.Grains;

public sealed record DeviceStateRow(
    Guid SourceId,
    Guid LogicalDeviceId,
    string? RawPayloadJson,
    string? TypedStateJson,
    DateTimeOffset CapturedAtUtc,
    DateTimeOffset? ObservedAtUtc,
    long StateVersion);
