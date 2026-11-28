using Reeve.Contracts;

namespace Reeve.Application.Dashboard;

public interface IDashboardService
{
    Task<IReadOnlyCollection<UserDashboardResponse>> GetUserDashboardsAsync(
        Guid userId, CancellationToken ct = default);

    Task<UserDashboardResponse> CreateUserDashboardAsync(
        Guid userId, CreateUserDashboardRequest request, CancellationToken ct = default);

    Task<UserDashboardResponse> UpdateUserDashboardAsync(
        Guid userId, Guid dashboardId, UpdateUserDashboardRequest request, CancellationToken ct = default);

    Task DeleteUserDashboardAsync(
        Guid userId, Guid dashboardId, CancellationToken ct = default);

    Task<SharedDashboardResponse> PublishUserDashboardAsync(
        Guid userId, Guid dashboardId, CancellationToken ct = default);

    Task<IReadOnlyCollection<SharedDashboardResponse>> GetSharedDashboardsAsync(
        CancellationToken ct = default);

    Task<SharedDashboardResponse> CreateSharedDashboardAsync(
        CreateSharedDashboardRequest request, CancellationToken ct = default);

    Task<SharedDashboardResponse> UpdateSharedDashboardAsync(
        Guid dashboardId, UpdateSharedDashboardRequest request, CancellationToken ct = default);

    Task DeleteSharedDashboardAsync(
        Guid dashboardId, CancellationToken ct = default);

    Task SetDefaultSharedDashboardAsync(
        Guid? dashboardId, CancellationToken ct = default);

    Task<IReadOnlyCollection<UserTabEntryResponse>> GetTabConfigAsync(
        Guid userId, bool includeShared, CancellationToken ct = default);

    Task UpdateTabConfigAsync(
        Guid userId, UpdateTabConfigRequest request, CancellationToken ct = default);

    Task PinSharedDashboardAsync(
        Guid userId, PinSharedDashboardRequest request, CancellationToken ct = default);

    Task UnpinSharedDashboardAsync(
        Guid userId, Guid sharedDashboardId, CancellationToken ct = default);
}
