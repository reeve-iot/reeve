using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services.Onboarding;

public sealed class OnboardingApiClient : IOnboardingApiClient
{
    public static readonly TimeSpan CompleteDeadline = TimeSpan.FromMinutes(3);

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient httpClient;
    private readonly ISessionManager sessionManager;

    private readonly HttpClient relayClient;

    public OnboardingApiClient(HttpClient httpClient, ISessionManager sessionManager, ICookieSessionStore? cookies = null)
    {
        this.httpClient = httpClient;
        this.sessionManager = sessionManager;
        this.relayClient = BuildRelayClient(httpClient, cookies);
    }

    private static HttpClient BuildRelayClient(HttpClient shared, ICookieSessionStore? cookies)
    {
        if (shared.Timeout == Timeout.InfiniteTimeSpan || shared.Timeout >= CompleteDeadline)
        {
            return shared;
        }

        if (cookies is null)
        {
            return shared;
        }

        return new HttpClient(ApiHttpHandlerFactory.Create(cookies.Container))
        {
            Timeout = CompleteDeadline,
        };
    }

    public Task<IReadOnlyList<DeviceOnboardingOfferDto>> GetOffersAsync(CancellationToken ct = default)
    {
        return SendAuthorizedAsync<IReadOnlyList<DeviceOnboardingOfferDto>>(HttpMethod.Get, "/api/onboarding/offers", null, ct);
    }

    public Task<DeviceOnboardingSessionDto> InitiateAsync(InitiateDeviceOnboardingRequest request, CancellationToken ct = default)
    {
        return SendAuthorizedAsync<DeviceOnboardingSessionDto>(HttpMethod.Post, "/api/onboarding/initiate", request, ct);
    }

    public Task<DeviceOnboardingSessionDto> CompleteAsync(CompleteDeviceOnboardingRequest request, CancellationToken ct = default)
    {
        return SendAuthorizedAsync<DeviceOnboardingSessionDto>(
            HttpMethod.Post, "/api/onboarding/complete", request, ct, relayClient);
    }

    public TimeSpan EffectiveCompleteDeadline => relayClient.Timeout;

    public Task<DeviceOnboardingSessionDto> GetSessionAsync(string sessionId, CancellationToken ct = default)
    {
        return SendAuthorizedAsync<DeviceOnboardingSessionDto>(HttpMethod.Get, $"/api/onboarding/session/{sessionId}", null, ct);
    }

    public Task<DeviceOnboardingSessionDto> CancelAsync(string sessionId, CancellationToken ct = default)
    {
        return SendAuthorizedAsync<DeviceOnboardingSessionDto>(
            HttpMethod.Post, $"/api/onboarding/session/{sessionId}/cancel", null, ct);
    }

    private async Task<T> SendAuthorizedAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        HttpClient? over = null)
    {
        try
        {
            return await SendAsync<T>(over ?? httpClient, sessionManager.BaseUrl, method, path, body, cancellationToken);
        }
        catch (ApiException exception) when (exception.StatusCode == (int)HttpStatusCode.Unauthorized)
        {
            await sessionManager.NotifyUnauthorizedAsync(cancellationToken);
            throw;
        }
    }

    private static async Task<T> SendAsync<T>(
        HttpClient client,
        string baseUrl,
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(new Uri(baseUrl), path));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: SerializerOptions);
        }

        using var response = await client.SendAsync(request, cancellationToken);
        await EnsureSuccessStatusCodeAsync(response, cancellationToken);

        var result = await response.Content.ReadFromJsonAsync<T>(SerializerOptions, cancellationToken);
        return result ?? throw new ApiException((int)response.StatusCode, "The server returned an empty response.");
    }

    private static async Task EnsureSuccessStatusCodeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var message = response.ReasonPhrase ?? "The request failed.";
        if (response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
        {
            try
            {
                var problem = await response.Content.ReadFromJsonAsync<ProblemDetailsPayload>(SerializerOptions, cancellationToken);
                if (problem is not null && (!string.IsNullOrWhiteSpace(problem.Detail) || !string.IsNullOrWhiteSpace(problem.Title)))
                {
                    message = problem.Detail ?? problem.Title ?? message;
                }
            }
            catch
            {
            }
        }

        throw new ApiException((int)response.StatusCode, message);
    }

    private sealed record ProblemDetailsPayload(string? Title, string? Detail, int? Status);
}
