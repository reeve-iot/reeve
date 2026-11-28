using Reeve.Contracts;

namespace Reeve.Application.Household;

public interface IHouseholdService
{
    Task<IReadOnlyCollection<RoomResponse>> GetRoomsAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<RoomResponse> CreateRoomAsync(Guid actorUserId, CreateRoomRequest request, CancellationToken cancellationToken = default);

    Task<RoomResponse> UpdateRoomAsync(Guid actorUserId, Guid roomId, UpdateRoomRequest request, CancellationToken cancellationToken = default);

    Task DeleteRoomAsync(Guid actorUserId, Guid roomId, CancellationToken cancellationToken = default);

    Task<DeviceAssignmentResponse> UpdateDeviceAssignmentAsync(Guid actorUserId, Guid deviceId, UpdateDeviceAssignmentRequest request, CancellationToken cancellationToken = default);

    Task<DeviceMetadataResponse> UpdateDeviceMetadataAsync(Guid actorUserId, Guid deviceId, UpdateDeviceMetadataRequest request, CancellationToken cancellationToken = default);

    Task<HomeResponse> GetHomeAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<HomeResponse> UpdateHomeLocationAsync(Guid actorUserId, UpdateHomeLocationRequest request, CancellationToken cancellationToken = default);

    Task<HomeResponse> UpdateHomeSettingsAsync(Guid actorUserId, UpdateHomeSettingsRequest request, CancellationToken cancellationToken = default);
}
