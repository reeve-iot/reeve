using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services.ActionFlows;

public sealed class ActionFlowApiClient : IActionFlowApiClient
{
    public static readonly TimeSpan SubmitDeadline = TimeSpan.FromSeconds(200);

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient httpClient;
    private readonly HttpClient submitClient;
    private readonly ISessionManager sessionManager;

    public ActionFlowApiClient(HttpClient httpClient, ISessionManager sessionManager, ICookieSessionStore? cookies = null)
    {
        this.httpClient = httpClient;
        this.sessionManager = sessionManager;
        submitClient = BuildSubmitClient(httpClient, cookies);
    }

    private static HttpClient BuildSubmitClient(HttpClient shared, ICookieSessionStore? cookies)
    {
        if (shared.Timeout == Timeout.InfiniteTimeSpan || shared.Timeout >= SubmitDeadline || cookies is null)
        {
            return shared;
        }

        return new HttpClient(ApiHttpHandlerFactory.Create(cookies.Container)) { Timeout = SubmitDeadline };
    }

    public Task<IReadOnlyList<PluginInstanceResponse>> GetInstancesAsync(CancellationToken ct = default) =>
        SendAsync<IReadOnlyList<PluginInstanceResponse>>(httpClient, HttpMethod.Get, "/api/plugins/instances", null, ct);

    public Task<ConfigFlowStartResponse> StartAsync(Guid instanceId, string actionId, CancellationToken ct = default) =>
        SendAsync<ConfigFlowStartResponse>(
            httpClient,
            HttpMethod.Post,
            $"/api/plugins/{instanceId}/actions/{Uri.EscapeDataString(actionId)}/start",
            null,
            ct);

    public Task<ConfigFlowSubmitResponse> SubmitAsync(
        string flowId, string stepId, IReadOnlyDictionary<string, object?> answers, CancellationToken ct = default) =>
        SendAsync<ConfigFlowSubmitResponse>(
            submitClient,
            HttpMethod.Post,
            $"/api/plugins/config-flow/{Uri.EscapeDataString(flowId)}/submit",
            new ConfigFlowSubmitRequest(stepId, answers),
            ct);

    public async Task AbortAsync(string flowId, CancellationToken ct = default) =>
        await SendAsync<object?>(
            httpClient, HttpMethod.Post, $"/api/plugins/config-flow/{Uri.EscapeDataString(flowId)}/abort", null, ct);

    private async Task<T> SendAsync<T>(HttpClient client, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, new Uri(new Uri(sessionManager.BaseUrl), path));
            if (body is not null)
            {
                request.Content = JsonContent.Create(body, options: SerializerOptions);
            }

            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw await FailureAsync(response, ct);
            }

            if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0)
            {
                return default!;
            }

            var result = await response.Content.ReadFromJsonAsync<T>(SerializerOptions, ct);
            return result ?? throw new ApiException((int)response.StatusCode, "The server returned an empty response.");
        }
        catch (ApiException exception) when (exception.StatusCode == (int)HttpStatusCode.Unauthorized)
        {
            await sessionManager.NotifyUnauthorizedAsync(ct);
            throw;
        }
    }

    private static Task<ApiException> FailureAsync(HttpResponseMessage response, CancellationToken ct) =>
        ApiProblemDetails.CreateExceptionAsync(response, ct);
}
