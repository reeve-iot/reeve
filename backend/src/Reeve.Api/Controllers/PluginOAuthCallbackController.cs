using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Application.Common;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Api.Http;

namespace Reeve.Api.Controllers;

/// <summary>Receives the third-party OAuth redirect and parks the exchanged tokens for the orchestrator.
/// Anonymous — the provider redirects without our cookie — so the single-use state binding is the security.</summary>
[ApiController]
[Route("api/plugins/oauth")]
[AllowAnonymous]
[EnableRateLimiting("auth")]
[NoResponseCompression]
public sealed partial class PluginOAuthCallbackController(
    OAuthStepHandler oauthHandler,
    IPluginOAuthEgress oauthEgress,
    IDataProtectionProvider dataProtectionProvider,
    IAuditWriter auditWriter,
    ILogger<PluginOAuthCallbackController> logger,
    ISecretResolver secretResolver) : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private readonly IDataProtector dataProtector = dataProtectionProvider.CreateProtector(PluginOAuthClientTokenStore.DataProtectorPurpose);

    /// <summary>GET /api/plugins/oauth/callback?code=...&amp;state=...</summary>
    [HttpGet("callback")]
    public async Task<IActionResult> Callback(
        [FromQuery] string? code,
        [FromQuery] string? state,
        [FromQuery] string? error,
        [FromQuery(Name = "error_description")] string? errorDescription,
        [FromQuery] string? flowId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(error))
        {
            var pendingState = string.IsNullOrWhiteSpace(state) ? null : await oauthHandler.PeekStateAsync(state, cancellationToken);
            if (pendingState is null)
            {
                logger.LogInformation("OAuth callback carried a provider error for no pending state; ignored.");
                return RenderErrorPage(error, errorDescription, null);
            }
            logger.LogWarning("OAuth provider returned error {Error} for flow {FlowId}.", LogValue.Safe(Bounded(error)), LogValue.Safe(pendingState.FlowId));
            await EmitAuditAsync("plugin.oauth.callback_provider_error", null,
                new { flowId = pendingState.FlowId, error = Bounded(error), errorDescription = Bounded(errorDescription) }, cancellationToken);
            return RenderErrorPage(error, errorDescription, pendingState);
        }

        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state))
        {
            logger.LogInformation("OAuth callback without code or state; ignored.");
            return BadRequest("Missing required code/state parameters.");
        }

        var stateRecord = await oauthHandler.ConsumeStateAsync(state, cancellationToken);
        if (stateRecord is null)
        {
            logger.LogInformation("OAuth callback received an unknown or already-consumed state; ignored.");
            return BadRequest("State is invalid or has already been consumed.");
        }

        if (!string.IsNullOrEmpty(flowId) && !string.Equals(flowId, stateRecord.FlowId, StringComparison.Ordinal))
        {
            await EmitAuditAsync("plugin.oauth.callback_state_invalid", stateRecord.PluginInstanceId == Guid.Empty ? null : stateRecord.PluginInstanceId,
                new { reason = "flow_binding_mismatch", expected = stateRecord.FlowId, actual = Bounded(flowId) }, cancellationToken);
            logger.LogWarning("OAuth callback state-to-flow binding mismatch. Expected {Expected}, got {Actual}.", LogValue.Safe(stateRecord.FlowId), LogValue.Safe(Bounded(flowId)));
            return BadRequest("Callback flow binding does not match the stored state.");
        }

        OAuthTokenResponse tokenResponse;
        try
        {
            tokenResponse = await ExchangeCodeAsync(stateRecord, code, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "OAuth token exchange failed for flow {FlowId}.", stateRecord.FlowId);
            await EmitAuditAsync("plugin.oauth.callback_token_exchange_failed", null,
                new { flowId = stateRecord.FlowId, pluginTypeId = stateRecord.PluginTypeId }, cancellationToken);
            return RenderErrorPage("oauth_token_exchange_failed", null, stateRecord);
        }

        var expiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(tokenResponse.ExpiresIn);
        var pending = new PendingOAuthTokens(
            AccessTokenEncrypted: dataProtector.Protect(tokenResponse.AccessToken),
            RefreshTokenEncrypted: tokenResponse.RefreshToken is null ? null : dataProtector.Protect(tokenResponse.RefreshToken),
            ExpiresAtUtc: expiresAtUtc,
            Scope: tokenResponse.Scope ?? string.Join(' ', stateRecord.Scopes));
        await oauthHandler.SavePendingTokensAsync(stateRecord.FlowId, stateRecord.StepId, pending, cancellationToken);

        await EmitAuditAsync("plugin.oauth.flow_completed", null, new
        {
            flowId = stateRecord.FlowId,
            stepId = stateRecord.StepId,
            pluginTypeId = stateRecord.PluginTypeId,
        }, cancellationToken);

        LogCallbackSucceeded(logger, stateRecord.FlowId, stateRecord.StepId);

        return RenderSuccessPage(stateRecord.FlowId, stateRecord.StepId);
    }

    private async Task<OAuthTokenResponse> ExchangeCodeAsync(OAuthStateRecord stateRecord, string code, CancellationToken cancellationToken)
    {
        var clientSecret = stateRecord.ClientSecret;
        if (SecretReferenceParser.IsReference(clientSecret))
        {
            try
            {
                clientSecret = (await secretResolver.ResolveAsync(clientSecret[4..], cancellationToken).ConfigureAwait(false)).Value;
            }
            catch (SecretProviderException ex)
            {
                await auditWriter.WriteAsync(new Reeve.Application.Auditing.AuditEntry(stateRecord.UserId,
                    "secrets.resolve_failed", "PluginConfigFlow", null,
                    new { reference = stateRecord.ClientSecret, failure = ex.Kind.ToString(), pluginTypeId = stateRecord.PluginTypeId }), cancellationToken);
                throw new InvalidOperationException($"OAuth flow could not resolve its client secret reference: {ex.Kind}.");
            }
        }
        using var client = oauthEgress.CreateTokenClient(stateRecord.PluginTypeId, stateRecord.PluginInstanceId, stateRecord.GrantedHosts);

        var form = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = stateRecord.ExpectedRedirectUri,
            ["client_id"] = stateRecord.ClientId,
            ["client_secret"] = clientSecret,
        };
        if (!string.IsNullOrEmpty(stateRecord.CodeVerifier))
        {
            form["code_verifier"] = stateRecord.CodeVerifier;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, stateRecord.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await client.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            LogTokenExchangeFailed(logger, response.StatusCode, body);
            throw new InvalidOperationException($"Token endpoint returned {response.StatusCode}.");
        }
        LogTokenExchangeSucceeded(logger, response.StatusCode);

        var parsed = JsonSerializer.Deserialize<OAuthTokenResponse>(body, JsonOpts);
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.AccessToken))
        {
            throw new InvalidOperationException("Token response missing access_token.");
        }
        if (parsed.ExpiresIn <= 0) parsed = parsed with { ExpiresIn = parsed.RefreshToken is null ? int.MaxValue : 3600 };
        return parsed;
    }

    private ContentResult RenderSuccessPage(string flowId, string stepId)
        => RenderPage(PluginOAuthCallbackPage.Success(flowId, stepId), StatusCodes.Status200OK);

    private ContentResult RenderErrorPage(string error, string? description, OAuthStateRecord? stateRecord)
        => RenderPage(PluginOAuthCallbackPage.Failure(error, description, stateRecord?.FlowId, stateRecord?.StepId),
            StatusCodes.Status400BadRequest);

    private ContentResult RenderPage(PluginOAuthCallbackPage page, int statusCode)
    {
        Response.Headers.ContentSecurityPolicy = page.ContentSecurityPolicy;
        return new ContentResult { Content = page.Html, ContentType = "text/html; charset=utf-8", StatusCode = statusCode };
    }

    internal const int MaxEchoedLength = 200;

    private static string? Bounded(string? callerText) =>
        callerText is { Length: > MaxEchoedLength } ? callerText[..MaxEchoedLength] : callerText;

    private async Task EmitAuditAsync(string action, Guid? entityId, object? metadata, CancellationToken cancellationToken)
    {
        try
        {
            await auditWriter.WriteAsync(new AuditEntry(null, action, "PluginOAuth", entityId, metadata), cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to emit audit event {Action}.", action);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "OAuth callback for flow {FlowId} step {StepId} succeeded; tokens parked for orchestrator pickup.")]
    private static partial void LogCallbackSucceeded(ILogger logger, string flowId, string stepId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "OAuth token exchange failed: {Status}. Body: {Body}")]
    private static partial void LogTokenExchangeFailed(ILogger logger, System.Net.HttpStatusCode status, string body);

    [LoggerMessage(Level = LogLevel.Debug, Message = "OAuth token exchange succeeded with status {Status}.")]
    private static partial void LogTokenExchangeSucceeded(ILogger logger, System.Net.HttpStatusCode status);

    private sealed record OAuthTokenResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("access_token")] public string AccessToken { get; init; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("refresh_token")] public string? RefreshToken { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("expires_in")] public int ExpiresIn { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("scope")] public string? Scope { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("token_type")] public string? TokenType { get; init; }
    }
}
