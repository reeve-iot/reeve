using Reeve.Contracts;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Abstractions;

public interface IReeveApiClient
{
    Task<IReadOnlyCollection<RoomResponse>> GetRoomsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetDevicesAsync(CancellationToken cancellationToken = default);

    Task<TypedDeviceDetailResponse> GetDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default);

    Task<DeviceAreaLabelsResponse> GetDeviceAreaLabelsAsync(Guid deviceId, CancellationToken cancellationToken = default);

    Task<DeviceHistoryResponse> GetDeviceHistoryAsync(Guid deviceId, string? metricName = null, DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, int? limit = null, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<SceneSummaryResponse>> GetScenesAsync(CancellationToken cancellationToken = default);

    Task<MainMeterDevicesResponse> GetMainMeterDevicesAsync(CancellationToken cancellationToken = default);
    Task<SceneActivationResult> ActivateSceneAsync(Guid sceneId, CancellationToken cancellationToken = default);

    Task<HistoricalChartResponse> GetChartSeriesAsync(Guid deviceId, string metricName, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default);

    Task<DeviceCommandResponse> SendCanonicalCommandAsync(Guid deviceId, DeviceCommand command, CancellationToken cancellationToken = default);

    Task<DeviceMetadataResponse> UpdateDeviceMetadataAsync(Guid deviceId, UpdateDeviceMetadataRequest request, CancellationToken cancellationToken = default);
    Task<DeviceAssignmentResponse> UpdateDeviceAssignmentAsync(Guid deviceId, UpdateDeviceAssignmentRequest request, CancellationToken cancellationToken = default);

    Task<PagedResult<LogicalDeviceDto>> GetLogicalDevicesAsync(int pageIndex = 0, int pageSize = 20, CancellationToken cancellationToken = default);
    Task<LogicalDeviceDto> GetLogicalDeviceAsync(Guid logicalDeviceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<AutomationSummaryResponse>> GetAutomationsAsync(CancellationToken cancellationToken = default);

    Task UpdateMyLocationAsync(UpdateUserLocationRequest request, CancellationToken cancellationToken = default);
    Task<UserLocationResponse> GetMyLatestLocationAsync(DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default);
    Task<UserLocationResponse> GetUserLatestLocationAsync(Guid userId, DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<UserLocationResponse>> GetLatestUserLocationsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<UserLocationResponse>> GetMyLatestDeviceLocationsAsync(CancellationToken cancellationToken = default);

    Task<UserPreferencesResponse> GetMyPreferencesAsync(CancellationToken cancellationToken = default);
    Task<UserPreferencesResponse> AddFavouriteAsync(Guid deviceId, CancellationToken cancellationToken = default);
    Task<UserPreferencesResponse> RemoveFavouriteAsync(Guid deviceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<AdminUserResponse>> GetUsersAsync(CancellationToken cancellationToken = default);
    Task<AdminUserResponse> UpdateUserAsync(Guid userId, UpdateAdminUserRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<UserDeviceAccessResponse>> GetUserDeviceAccessAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<UserDeviceAccessResponse> UpdateUserDeviceAccessAsync(Guid userId, Guid deviceId, UpdateUserDeviceAccessRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<AuditEntryResponse>> GetAuditEntriesAsync(AuditLogFilter filter, CancellationToken cancellationToken = default);

    Task<HomeResponse> GetHomeAsync(CancellationToken cancellationToken = default);
    Task<HomeResponse> UpdateHomeLocationAsync(UpdateHomeLocationRequest request, CancellationToken cancellationToken = default);

    Task<string?> GetServerVersionAsync(CancellationToken cancellationToken = default);
}
