using Reeve.Contracts;

namespace Reeve.Mobile.Core.Models;

public sealed record DeviceSnapshot(
    Guid DeviceId,
    TypedDeviceDetailResponse Detail,
    DeviceHistoryResponse History,
    DateTimeOffset CapturedAtUtc);
