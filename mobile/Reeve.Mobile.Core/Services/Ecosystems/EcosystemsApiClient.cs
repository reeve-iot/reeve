using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services.Ecosystems;

public sealed class EcosystemsApiClient(HttpClient httpClient, ISessionManager sessionManager) : IEcosystemsApiClient
{
    private const string SwitchedOffErrorCode = "capability_switched_off";

    private const string StatusPath = "/api/integrations/matter-bridge";

    private const string OpenPath = "/api/integrations/matter-bridge/commissioning/open";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public Task<EcosystemsCommissioningResult> GetCommissioningStateAsync(CancellationToken cancellationToken = default) =>
        SendAsync<MatterBridgeStatusResponse>(
            HttpMethod.Get,
            StatusPath,
            body: null,
            project: status => status.Commissioning,
            mutates: false,
            cancellationToken);

    public Task<EcosystemsCommissioningResult> OpenCommissioningWindowAsync(CancellationToken cancellationToken = default) =>
        SendAsync<MatterBridgeCommissioningStateResponse>(
            HttpMethod.Post,
            OpenPath,
            body: new OpenMatterBridgeCommissioningRequest(),
            project: state => state,
            mutates: true,
            cancellationToken);

    private async Task<EcosystemsCommissioningResult> SendAsync<TPayload>(
        HttpMethod method,
        string path,
        object? body,
        Func<TPayload, MatterBridgeCommissioningStateResponse?> project,
        bool mutates,
        CancellationToken cancellationToken)
        where TPayload : class
    {
        var indeterminate = mutates
            ? EcosystemsFailureReason.OutcomeUnknown
            : EcosystemsFailureReason.Unreachable;

        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(method, new Uri(new Uri(sessionManager.BaseUrl), path));
            if (body is not null)
            {
                request.Content = JsonContent.Create(body, options: SerializerOptions);
            }

            response = await httpClient.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or UriFormatException)
        {
            return EcosystemsCommissioningResult.Failure(indeterminate);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                return await MapFailureAsync(response, indeterminate, cancellationToken);
            }

            string raw;
            try
            {
                raw = await response.Content.ReadAsStringAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
            {
                return EcosystemsCommissioningResult.Failure(indeterminate);
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                return EcosystemsCommissioningResult.NoSnapshot();
            }

            TPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<TPayload>(raw, SerializerOptions);
            }
            catch (JsonException)
            {
                return EcosystemsCommissioningResult.Failure(indeterminate);
            }

            if (payload is null)
            {
                return EcosystemsCommissioningResult.NoSnapshot();
            }

            var state = project(payload);
            return state is null
                ? EcosystemsCommissioningResult.NoSnapshot()
                : EcosystemsCommissioningResult.FromState(state);
        }
    }

    private async Task<EcosystemsCommissioningResult> MapFailureAsync(
        HttpResponseMessage response,
        EcosystemsFailureReason indeterminate,
        CancellationToken cancellationToken)
    {
        switch (response.StatusCode)
        {
            case HttpStatusCode.BadRequest:
                return EcosystemsCommissioningResult.Failure(EcosystemsFailureReason.BridgeNotConnected);

            case HttpStatusCode.Forbidden:
                return EcosystemsCommissioningResult.Failure(EcosystemsFailureReason.NotPermitted);

            case HttpStatusCode.Unauthorized:
                await sessionManager.NotifyUnauthorizedAsync(cancellationToken);
                return EcosystemsCommissioningResult.Failure(EcosystemsFailureReason.SessionExpired);

            case HttpStatusCode.Conflict:
                var problem = await ApiProblemDetails.CreateExceptionAsync(response, cancellationToken);
                return EcosystemsCommissioningResult.Failure(
                    problem.ErrorCode == SwitchedOffErrorCode ? EcosystemsFailureReason.SwitchedOff : indeterminate);

            default:
                return EcosystemsCommissioningResult.Failure(indeterminate);
        }
    }
}
