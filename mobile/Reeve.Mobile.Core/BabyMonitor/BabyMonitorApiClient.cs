using System.Net.Http.Json;
using System.Text.Json;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.BabyMonitor;

public sealed class BabyMonitorApiClient(HttpClient httpClient, ISessionManager sessionManager, TimeProvider timeProvider) : IBabyMonitorApiClient
{
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(10);

    private const string Root = "api/baby-monitor/profiles";
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly record struct Exchange(ApiOutcomeKind Kind, string? Text);

    public async Task<ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>> GetMyProfilesAsync(CancellationToken cancellationToken)
    {
        var outcome = await SendForValueAsync<List<BabyMonitorMyProfileResponse>>(
            BabyMonitorEndpoint.Mine, HttpMethod.Get, $"{Root}/mine", null, cancellationToken);
        return outcome.Value is { } list
            ? ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>.Ok(list)
            : ApiOutcome<IReadOnlyList<BabyMonitorMyProfileResponse>>.Failed(outcome.Kind);
    }

    public Task<ApiOutcome<BabyMonitorSessionResponse>> StartSessionAsync(Guid profileId, string installationId, CancellationToken cancellationToken)
        => SendForValueAsync<BabyMonitorSessionResponse>(
            BabyMonitorEndpoint.StartSession, HttpMethod.Post, $"{Root}/{profileId}/sessions",
            new BabyMonitorStartSessionRequest(installationId), cancellationToken);

    public Task<ApiOutcome<BabyMonitorStateResponse>> HeartbeatAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken)
        => SendForValueAsync<BabyMonitorStateResponse>(
            BabyMonitorEndpoint.Heartbeat, HttpMethod.Put, $"{Root}/{profileId}/sessions/{sessionId}/heartbeat", null, cancellationToken);

    public async Task<ApiOutcomeKind> EndSessionAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken)
        => (await ExchangeAsync(BabyMonitorEndpoint.EndSession, HttpMethod.Delete, $"{Root}/{profileId}/sessions/{sessionId}", null, cancellationToken)).Kind;

    public Task<ApiOutcome<BabyMonitorStateResponse>> GetStateAsync(Guid profileId, CancellationToken cancellationToken)
        => SendForValueAsync<BabyMonitorStateResponse>(
            BabyMonitorEndpoint.State, HttpMethod.Get, $"{Root}/{profileId}/state", null, cancellationToken);

    public async Task<ApiOutcomeKind> AcknowledgeAsync(Guid profileId, Guid episodeId, CancellationToken cancellationToken)
        => (await ExchangeAsync(BabyMonitorEndpoint.Acknowledge, HttpMethod.Post, $"{Root}/{profileId}/episodes/{episodeId}/acknowledge", null, cancellationToken)).Kind;

    public async Task<ApiOutcomeKind> RequestTestAlertAsync(Guid profileId, Guid sessionId, CancellationToken cancellationToken)
        => (await ExchangeAsync(BabyMonitorEndpoint.TestAlert, HttpMethod.Post, $"{Root}/{profileId}/sessions/{sessionId}/test-alert", null, cancellationToken)).Kind;

    private async Task<ApiOutcome<T>> SendForValueAsync<T>(
        BabyMonitorEndpoint endpoint, HttpMethod method, string path, object? body, CancellationToken cancellationToken)
        where T : class
    {
        var exchange = await ExchangeAsync(endpoint, method, path, body, cancellationToken);
        if (exchange.Kind != ApiOutcomeKind.Ok)
        {
            return ApiOutcome<T>.Failed(exchange.Kind);
        }

        try
        {
            var value = string.IsNullOrWhiteSpace(exchange.Text) ? null : JsonSerializer.Deserialize<T>(exchange.Text, SerializerOptions);
            return value is null || !IsComplete(value) ? ApiOutcome<T>.Failed(ApiOutcomeKind.OtherFailure) : ApiOutcome<T>.Ok(value);
        }
        catch (JsonException)
        {
            return ApiOutcome<T>.Failed(ApiOutcomeKind.OtherFailure);
        }
    }

    private static bool IsComplete(object value) => value switch
    {
        BabyMonitorStateResponse state => state.Health is not null,
        BabyMonitorSessionResponse session => session.State is { Health: not null },
        List<BabyMonitorMyProfileResponse> profiles => profiles.TrueForAll(profile => profile is { Name: not null }),
        _ => true,
    };

    private async Task<Exchange> ExchangeAsync(
        BabyMonitorEndpoint endpoint, HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var budget = new CancellationTokenSource(CallBudget, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        var wasAuthenticated = sessionManager.IsAuthenticated;
        int status;
        string? text;
        try
        {
            using var request = new HttpRequestMessage(method, new Uri(new Uri(sessionManager.BaseUrl), path));
            if (body is not null)
            {
                request.Content = JsonContent.Create(body, options: SerializerOptions);
            }

            using var response = await httpClient.SendAsync(request, linked.Token).ConfigureAwait(false);
            status = (int)response.StatusCode;
            text = await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new Exchange(ApiOutcomeKind.NetworkFailure, null);
        }
        catch (Exception exception) when (WriteOutcomeHandler.IsOutcome(exception))
        {
            return new Exchange(exception is WriteRefusedException ? ApiOutcomeKind.WriteRefused : ApiOutcomeKind.WriteUnconfirmed, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new Exchange(ApiOutcomeKind.NetworkFailure, null);
        }

        var kind = BabyMonitorOutcomes.Classify(endpoint, status, ErrorCodeOf(text));

        if (kind == ApiOutcomeKind.Unauthorized && wasAuthenticated && sessionManager.IsAuthenticated)
        {
            await NotifyUnauthorizedAsync(cancellationToken).ConfigureAwait(false);
        }

        return new Exchange(kind, text);
    }

    private async Task NotifyUnauthorizedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await sessionManager.NotifyUnauthorizedAsync(cancellationToken).WaitAsync(CallBudget, timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"BabyMonitorApiClient: unauthorized teardown failed — {ex.Message}");
        }
    }

    private static string? ErrorCodeOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "errorCode", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                {
                    return property.Value.GetString();
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
