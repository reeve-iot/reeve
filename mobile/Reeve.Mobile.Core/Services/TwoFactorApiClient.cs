using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class TwoFactorApiClient(HttpClient httpClient, ISessionManager sessionManager) : ITwoFactorApiClient
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public Task<TotpStatusClientResponse> GetStatusAsync(CancellationToken cancellationToken = default) =>
        TearDownOnDeadSessionAsync(
            () => SendAsync<TotpStatusClientResponse>(
                HttpMethod.Get, "/api/users/me/2fa/status", null, cancellationToken),
            cancellationToken);

    public Task<TotpEnrollClientResponse> BeginEnrollmentAsync(
        TotpEnrollRequest request, CancellationToken cancellationToken = default) =>
        TearDownOnDeadSessionAsync(
            () => SendAsync<TotpEnrollClientResponse>(
                HttpMethod.Post, "/api/users/me/2fa/enroll", request, cancellationToken),
            cancellationToken);

    public Task ConfirmEnrollmentAsync(
        TotpVerifyEnrollmentRequest request, CancellationToken cancellationToken = default) =>
        TearDownOnDeadSessionAsync(
            () => SendAsync(HttpMethod.Post, "/api/users/me/2fa/verify-enrollment", request, cancellationToken),
            cancellationToken);

    public Task DisableAsync(TotpDisableRequest request, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Delete, "/api/users/me/2fa", request, cancellationToken);

    public Task<BackupCodeRegenerateResponse> RegenerateBackupCodesAsync(
        BackupCodeRegenerateRequest request, CancellationToken cancellationToken = default) =>
        SendAsync<BackupCodeRegenerateResponse>(
            HttpMethod.Post, "/api/users/me/2fa/backup-codes/regenerate", request, cancellationToken);

    private async Task<T> TearDownOnDeadSessionAsync<T>(Func<Task<T>> send, CancellationToken cancellationToken)
    {
        try
        {
            return await send();
        }
        catch (ApiException exception) when (exception.StatusCode == (int)HttpStatusCode.Unauthorized)
        {
            await sessionManager.NotifyUnauthorizedAsync(cancellationToken);
            throw;
        }
    }

    private async Task TearDownOnDeadSessionAsync(Func<Task> send, CancellationToken cancellationToken)
    {
        try
        {
            await send();
        }
        catch (ApiException exception) when (exception.StatusCode == (int)HttpStatusCode.Unauthorized)
        {
            await sessionManager.NotifyUnauthorizedAsync(cancellationToken);
            throw;
        }
    }

    private async Task SendAsync(
        HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(method, path, body);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private async Task<T> SendAsync<T>(
        HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(method, path, body);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var result = await response.Content.ReadFromJsonAsync<T>(SerializerOptions, cancellationToken);
        return result ?? throw new ApiException((int)response.StatusCode, "The server returned an empty response.");
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path, object? body)
    {
        var request = new HttpRequestMessage(method, new Uri(new Uri(sessionManager.BaseUrl), path));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: SerializerOptions);
        }

        return request;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        throw await ApiProblemDetails.CreateExceptionAsync(response, cancellationToken);
    }

}
