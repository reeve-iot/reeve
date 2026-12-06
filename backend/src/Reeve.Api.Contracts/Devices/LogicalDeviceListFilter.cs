namespace Reeve.Contracts.Devices;

public sealed record LogicalDeviceListFilter(
    Guid? RoomId = null,
    string? DeviceType = null,
    string? SearchTerm = null,
    int PageIndex = 0,
    int PageSize = 25);
