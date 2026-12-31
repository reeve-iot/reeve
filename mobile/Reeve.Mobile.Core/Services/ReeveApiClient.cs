using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Reeve.Contracts;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Models;

namespace Reeve.Mobile.Core.Services;

public sealed class ReeveApiClient(HttpClient httpClient, ISessionManager sessionManager) : IReeveApiClient
{
    private static readonly JsonSerializerOptions SerializerOptions = TolerantDeviceWire.Apply(new(JsonSerializerDefaults.Web)
    {
        Converters = { new TolerantSkipReasonConverter() },
    });

    public Task<IReadOnlyCollection<RoomResponse>> GetRoomsAsync(CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<IReadOnlyCollection<RoomResponse>>(HttpMethod.Get, "/api/rooms", null, cancellationToken);
    }

    public Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetDevicesAsync(CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<IReadOnlyCollection<TypedDeviceSummaryResponse>>(HttpMethod.Get, "/api/devices?view=lean", null, cancellationToken);
    }

    public Task<TypedDeviceDetailResponse> GetDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<TypedDeviceDetailResponse>(HttpMethod.Get, $"/api/devices/{deviceId}", null, cancellationToken);
    }

    public Task<DeviceAreaLabelsResponse> GetDeviceAreaLabelsAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<DeviceAreaLabelsResponse>(HttpMethod.Get, $"/api/devices/{deviceId}/area-labels", null, cancellationToken);
    }

    public Task<DeviceHistoryResponse> GetDeviceHistoryAsync(Guid deviceId, string? metricName = null, DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        var query = new Dictionary<string, string?>
        {
            ["metricName"] = metricName,
            ["fromUtc"] = fromUtc?.ToString("O"),
            ["toUtc"] = toUtc?.ToString("O"),
            ["limit"] = limit?.ToString(),
        };
        var path = QueryStringHelpers.AddQueryString($"/api/devices/{deviceId}/history", query);

        return SendAuthorizedAsync<DeviceHistoryResponse>(HttpMethod.Get, path, null, cancellationToken);
    }

    public Task<IReadOnlyCollection<SceneSummaryResponse>> GetScenesAsync(CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<IReadOnlyCollection<SceneSummaryResponse>>(HttpMethod.Get, "/api/scenes", null, cancellationToken);
    }

    public Task<MainMeterDevicesResponse> GetMainMeterDevicesAsync(CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<MainMeterDevicesResponse>(HttpMethod.Get, "/api/utility/meters/main-devices", null, cancellationToken);
    }

    public Task<SceneActivationResult> ActivateSceneAsync(Guid sceneId, CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<SceneActivationResult>(HttpMethod.Post, $"/api/scenes/{sceneId}/activate", null, cancellationToken);
    }

    public Task<HistoricalChartResponse> GetChartSeriesAsync(Guid deviceId, string metricName, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default)
    {
        var request = new HistoricalChartRequest(fromUtc, toUtc, new[] { new AnalyticsSeriesConfig(deviceId, metricName) });
        return SendAuthorizedAsync<HistoricalChartResponse>(HttpMethod.Post, "/api/analytics/chart", request, cancellationToken);
    }

    public Task<DeviceCommandResponse> SendCanonicalCommandAsync(Guid deviceId, DeviceCommand command, CancellationToken cancellationToken = default)
    {
        var request = new CanonicalDeviceCommandRequest(command.DeviceType, command.Values);
        return SendAuthorizedAsync<DeviceCommandResponse>(
            HttpMethod.Post,
            $"/api/devices/{deviceId}/canonical-commands",
            request,
            cancellationToken);
    }

    public Task<DeviceMetadataResponse> UpdateDeviceMetadataAsync(Guid deviceId, UpdateDeviceMetadataRequest request, CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<DeviceMetadataResponse>(HttpMethod.Put, $"/api/devices/{deviceId}/metadata", request, cancellationToken);
    }

    public Task<DeviceAssignmentResponse> UpdateDeviceAssignmentAsync(Guid deviceId, UpdateDeviceAssignmentRequest request, CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<DeviceAssignmentResponse>(HttpMethod.Put, $"/api/devices/{deviceId}/assignment", request, cancellationToken);
    }

    public Task<PagedResult<LogicalDeviceDto>> GetLogicalDevicesAsync(int pageIndex = 0, int pageSize = 20, CancellationToken cancellationToken = default)
    {
        var path = QueryStringHelpers.AddQueryString("/api/logical-devices", new Dictionary<string, string?>
        {
            ["pageIndex"] = pageIndex.ToString(),
            ["pageSize"] = pageSize.ToString(),
        });
        return SendAuthorizedAsync<PagedResult<LogicalDeviceDto>>(HttpMethod.Get, path, null, cancellationToken);
    }

    public Task<LogicalDeviceDto> GetLogicalDeviceAsync(Guid logicalDeviceId, CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<LogicalDeviceDto>(HttpMethod.Get, $"/api/logical-devices/{logicalDeviceId}", null, cancellationToken);
    }

    public Task<IReadOnlyCollection<AutomationSummaryResponse>> GetAutomationsAsync(CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<IReadOnlyCollection<AutomationSummaryResponse>>(HttpMethod.Get, "/api/automations", null, cancellationToken);
    }

    public Task UpdateMyLocationAsync(UpdateUserLocationRequest request, CancellationToken cancellationToken = default)
    {
        return SendAuthorizedVoidAsync(HttpMethod.Post, "/api/locations/me", request, cancellationToken);
    }

    public Task<UserLocationResponse> GetMyLatestLocationAsync(DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default)
    {
        var queryParams = new Dictionary<string, string?>();
        if (deviceKind.HasValue) queryParams["deviceKind"] = deviceKind.Value.ToString();
        if (!string.IsNullOrEmpty(reporterLabel)) queryParams["reporterLabel"] = reporterLabel;

        var path = QueryStringHelpers.AddQueryString("/api/locations/me/latest", queryParams);
        return SendAuthorizedAsync<UserLocationResponse>(HttpMethod.Get, path, null, cancellationToken);
    }

    public Task<IReadOnlyCollection<UserLocationResponse>> GetLatestUserLocationsAsync(CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<IReadOnlyCollection<UserLocationResponse>>(HttpMethod.Get, "/api/locations/users/latest", null, cancellationToken);
    }

    public Task<IReadOnlyCollection<UserLocationResponse>> GetMyLatestDeviceLocationsAsync(CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<IReadOnlyCollection<UserLocationResponse>>(HttpMethod.Get, "/api/locations/me/devices/latest", null, cancellationToken);
    }

    public Task<UserLocationResponse> GetUserLatestLocationAsync(Guid userId, DeviceKind? deviceKind = null, string? reporterLabel = null, CancellationToken cancellationToken = default)
    {
        var queryParams = new Dictionary<string, string?>();
        if (deviceKind.HasValue) queryParams["deviceKind"] = deviceKind.Value.ToString();
        if (!string.IsNullOrEmpty(reporterLabel)) queryParams["reporterLabel"] = reporterLabel;

        var path = QueryStringHelpers.AddQueryString($"/api/locations/user/{userId}/latest", queryParams);
        return SendAuthorizedAsync<UserLocationResponse>(HttpMethod.Get, path, null, cancellationToken);
    }

    public Task<UserPreferencesResponse> GetMyPreferencesAsync(CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<UserPreferencesResponse>(HttpMethod.Get, "/api/users/me/preferences", null, cancellationToken);
    }

    public Task<UserPreferencesResponse> AddFavouriteAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<UserPreferencesResponse>(HttpMethod.Put, $"/api/users/me/preferences/favorites/{deviceId}", null, cancellationToken);
    }

    public Task<UserPreferencesResponse> RemoveFavouriteAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<UserPreferencesResponse>(HttpMethod.Delete, $"/api/users/me/preferences/favorites/{deviceId}", null, cancellationToken);
    }

    public Task<IReadOnlyCollection<AdminUserResponse>> GetUsersAsync(CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<IReadOnlyCollection<AdminUserResponse>>(HttpMethod.Get, "/api/admin/users", null, cancellationToken);
    }

    public Task<AdminUserResponse> UpdateUserAsync(Guid userId, UpdateAdminUserRequest request, CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<AdminUserResponse>(HttpMethod.Put, $"/api/admin/users/{userId}", request, cancellationToken);
    }

    public Task<IReadOnlyCollection<UserDeviceAccessResponse>> GetUserDeviceAccessAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<IReadOnlyCollection<UserDeviceAccessResponse>>(HttpMethod.Get, $"/api/admin/users/{userId}/device-access", null, cancellationToken);
    }

    public Task<UserDeviceAccessResponse> UpdateUserDeviceAccessAsync(Guid userId, Guid deviceId, UpdateUserDeviceAccessRequest request, CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<UserDeviceAccessResponse>(HttpMethod.Put, $"/api/admin/users/{userId}/device-access/{deviceId}", request, cancellationToken);
    }

    public async Task<IReadOnlyCollection<AuditEntryResponse>> GetAuditEntriesAsync(AuditLogFilter filter, CancellationToken cancellationToken = default)
    {
        var query = new List<string>();
        if (filter.FromUtc.HasValue) query.Add($"fromUtc={Uri.EscapeDataString(filter.FromUtc.Value.ToString("O"))}");
        if (filter.ToUtc.HasValue) query.Add($"toUtc={Uri.EscapeDataString(filter.ToUtc.Value.ToString("O"))}");
        if (!string.IsNullOrEmpty(filter.EventType)) query.Add($"eventType={Uri.EscapeDataString(filter.EventType)}");
        if (!string.IsNullOrEmpty(filter.Scope)) query.Add($"scope={Uri.EscapeDataString(filter.Scope)}");

        var path = "/api/admin/audit";
        if (query.Count > 0) path += "?" + string.Join("&", query);

        var result = await SendAuthorizedAsync<PaginatedAuditEntriesResponse>(HttpMethod.Get, path, null, cancellationToken);
        return result.Entries ?? [];
    }

    public Task<HomeResponse> GetHomeAsync(CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<HomeResponse>(HttpMethod.Get, "/api/home", null, cancellationToken);
    }

    public Task<HomeResponse> UpdateHomeLocationAsync(UpdateHomeLocationRequest request, CancellationToken cancellationToken = default)
    {
        return SendAuthorizedAsync<HomeResponse>(HttpMethod.Put, "/api/home/location", request, cancellationToken);
    }

    public async Task<string?> GetServerVersionAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAuthorizedAsync<ServerVersionResponse>(HttpMethod.Get, "/api/system/status", null, cancellationToken);
        return response.Version;
    }

    private async Task<T> SendAuthorizedAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        try
        {
            return await SendAsync<T>(sessionManager.BaseUrl, method, path, body, cancellationToken);
        }
        catch (ApiException exception) when (exception.StatusCode == (int)HttpStatusCode.Unauthorized)
        {
            await sessionManager.NotifyUnauthorizedAsync(cancellationToken);
            throw;
        }
    }

    private async Task SendAuthorizedVoidAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        try
        {
            await SendAsyncVoid(sessionManager.BaseUrl, method, path, body, cancellationToken);
        }
        catch (ApiException exception) when (exception.StatusCode == (int)HttpStatusCode.Unauthorized)
        {
            await sessionManager.NotifyUnauthorizedAsync(cancellationToken);
            throw;
        }
    }

    private async Task<T> SendAsync<T>(string baseUrl, HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(new Uri(baseUrl), path));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: SerializerOptions);
        }

        using var response = await httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessStatusCodeAsync(response, cancellationToken);

        var result = await response.Content.ReadFromJsonAsync<T>(SerializerOptions, cancellationToken);
        return result ?? throw new ApiException((int)response.StatusCode, "The server returned an empty response.");
    }

    private async Task SendAsyncVoid(string baseUrl, HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(new Uri(baseUrl), path));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: SerializerOptions);
        }

        using var response = await httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessStatusCodeAsync(response, cancellationToken);
    }

    private static async Task EnsureSuccessStatusCodeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        throw await ApiProblemDetails.CreateExceptionAsync(response, cancellationToken);
    }

}
