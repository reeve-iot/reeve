using Reeve.Contracts;

namespace Reeve.Mobile.Core.Models;

public sealed record DashboardSnapshot(
    IReadOnlyCollection<RoomResponse> Rooms,
    IReadOnlyCollection<TypedDeviceSummaryResponse> Devices,
    DateTimeOffset CapturedAtUtc);
