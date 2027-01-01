using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.Models;

public sealed record FavouritesCopy(
    SessionIdentity Owner,
    IReadOnlyList<Guid> DeviceIds,
    IReadOnlyList<TypedDeviceSummaryResponse> Devices,
    ViewMode ViewMode,
    DateTimeOffset ReadAtUtc);
