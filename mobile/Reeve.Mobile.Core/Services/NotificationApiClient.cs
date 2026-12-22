using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class NotificationApiClient(HttpClient httpClient, ISessionManager sessionManager) : INotificationApiClient
{
    public const int PageSize = 50;

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public async Task<UserNotificationListResponse> GetAfterAsync(long? after, CancellationToken cancellationToken = default)
    {
        var path = after is { } id
            ? string.Create(CultureInfo.InvariantCulture, $"/api/notifications?after={id}&limit={PageSize}")
            : "/api/notifications";
        using var response = await httpClient
            .GetAsync(new Uri(new Uri(sessionManager.BaseUrl), path), cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await sessionManager.NotifyUnauthorizedAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await ApiProblemDetails.CreateExceptionAsync(response, cancellationToken).ConfigureAwait(false);
        }

        return await response.Content
                .ReadFromJsonAsync<UserNotificationListResponse>(SerializerOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new ApiException((int)response.StatusCode, "The server returned an empty response.");
    }
}
