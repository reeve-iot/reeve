using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Auditing;
using Reeve.Application.Common;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using StackExchange.Redis;

using Reeve.Application.Secrets;
namespace Reeve.Infrastructure.Plugins.OAuth;

public sealed partial class OAuthStepHandler(
    IConnectionMultiplexer redis,
    IOptions<PluginOAuthOptions> options,
    IAuditWriter auditWriter,
    ILogger<OAuthStepHandler> logger,
    IPluginOAuthEgress egress)
{
    public const string RedirectPath = "/api/plugins/oauth/callback";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private readonly PluginOAuthOptions opts = options.Value;

    public string? ValidateDefinition(OAuth2StepDefinition definition, string pluginTypeId)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginTypeId);
        if (!string.Equals(definition.AuthorizationEndpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return "oauth_endpoint_must_be_https";
        }
        if (!string.Equals(definition.TokenEndpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return "oauth_endpoint_must_be_https";
        }
        if (!definition.Pkce && !opts.AllowNonPkcePluginTypes.Contains(pluginTypeId, StringComparer.Ordinal))
        {
            return "non_pkce_disabled";
        }
        if (string.IsNullOrWhiteSpace(definition.ClientId))
        {
            return "oauth_client_id_required";
        }
        if (string.IsNullOrWhiteSpace(definition.ClientSecret))
        {
            return "oauth_client_secret_required";
        }
        return null;
    }

    public async Task<string> BuildAuthorizationUrlAsync(
        OAuth2StepDefinition definition,
        OAuthStateBindingInput binding,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(binding);

        var validationError = ValidateDefinition(definition, binding.PluginTypeId)
            ?? (egress.AdmitsTokenEndpoint(binding.GrantedHosts, definition.TokenEndpoint) ? null : PluginOAuthDefinitionRejectedException.TokenEndpointNotGranted);
        if (validationError is not null)
        {
            throw new PluginOAuthDefinitionRejectedException(binding.PluginTypeId, validationError);
        }

        var state = GenerateState();
        string? codeVerifier = null;
        string? codeChallenge = null;
        if (definition.Pkce)
        {
            codeVerifier = GenerateCodeVerifier();
            codeChallenge = DeriveCodeChallenge(codeVerifier);
        }

        var record = new OAuthStateRecord
        {
            State = state,
            CodeVerifier = codeVerifier,
            FlowId = binding.FlowId,
            StepId = binding.StepId,
            PluginInstanceId = binding.PluginInstanceId,
            PluginTypeId = binding.PluginTypeId,
            UserId = binding.UserId,
            TokenEndpoint = definition.TokenEndpoint.AbsoluteUri,
            GrantedHosts = binding.GrantedHosts.ToArray(),
            ClientId = definition.ClientId,
            ClientSecret = definition.ClientSecret,
            Scopes = definition.Scopes,
            ExpectedRedirectUri = binding.RedirectUri,
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(opts.StateTtlSeconds),
        };

        var json = JsonSerializer.Serialize(record, JsonOpts);
        var db = redis.GetDatabase();
        await db.StringSetAsync(BuildStateKey(state), json, TimeSpan.FromSeconds(opts.StateTtlSeconds));

        var queryParams = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = definition.ClientId,
            ["redirect_uri"] = binding.RedirectUri,
            ["scope"] = string.Join(' ', definition.Scopes),
            ["state"] = state,
        };
        if (definition.Pkce && codeChallenge is not null)
        {
            queryParams["code_challenge"] = codeChallenge;
            queryParams["code_challenge_method"] = "S256";
        }
        if (definition.AdditionalAuthParams is not null)
        {
            foreach (var (k, v) in definition.AdditionalAuthParams)
            {
                queryParams[k] = v;
            }
        }

        var url = QueryHelpers.AddQueryString(definition.AuthorizationEndpoint.AbsoluteUri, queryParams);

        await auditWriter.WriteAsync(new AuditEntry(
            binding.UserId,
            "plugin.oauth.flow_started",
            "PluginOAuth",
            binding.PluginInstanceId,
            new
            {
                flowId = binding.FlowId,
                stepId = binding.StepId,
                pluginTypeId = binding.PluginTypeId,
                pluginInstanceId = binding.PluginInstanceId,
                pkce = definition.Pkce,
            }), cancellationToken);

        if (logger.IsEnabled(LogLevel.Information))
        {
            var flowId = LogValue.Safe(binding.FlowId);
            var pluginTypeId = LogValue.Safe(binding.PluginTypeId);
            var scopes = string.Join(',', definition.Scopes);
            LogOAuthFlowPluginTypeBuilt(logger, flowId, pluginTypeId, definition.Pkce, scopes);
        }

        return url;
    }

    public static string GenerateState()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return UrlSafeBase64(bytes);
    }

    public static string GenerateCodeVerifier()
    {
        Span<byte> bytes = stackalloc byte[64];
        RandomNumberGenerator.Fill(bytes);
        return UrlSafeBase64(bytes);
    }

    public static string DeriveCodeChallenge(string codeVerifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codeVerifier);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier), hash);
        return UrlSafeBase64(hash);
    }

    internal static string UrlSafeBase64(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    public static string BuildStateKey(string state) => $"oauth:state:{state}";

    public static string BuildPendingTokensKey(string flowId, string stepId) => $"oauth:pending:{flowId}:{stepId}";

    public async Task<OAuthStateRecord?> ConsumeStateAsync(string state, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(state);
        var key = BuildStateKey(state);
        return ReadStateRecord(key, await redis.GetDatabase().StringGetDeleteAsync(key));
    }

    public async Task<OAuthStateRecord?> PeekStateAsync(string state, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(state);
        var key = BuildStateKey(state);
        return ReadStateRecord(key, await redis.GetDatabase().StringGetAsync(key));
    }

    private OAuthStateRecord? ReadStateRecord(string key, RedisValue value)
    {
        if (value.IsNullOrEmpty)
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<OAuthStateRecord>((string)value!, JsonOpts);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "OAuth state record at key {Key} could not be deserialised.", LogValue.Safe(key));
            return null;
        }
    }

    public async Task SavePendingTokensAsync(string flowId, string stepId, PendingOAuthTokens tokens, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepId);
        ArgumentNullException.ThrowIfNull(tokens);
        var db = redis.GetDatabase();
        var json = JsonSerializer.Serialize(tokens, JsonOpts);
        await db.StringSetAsync(BuildPendingTokensKey(flowId, stepId), json, TimeSpan.FromSeconds(opts.StateTtlSeconds));
    }

    public async Task<PendingOAuthTokens?> ConsumePendingTokensAsync(string flowId, string stepId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepId);
        var db = redis.GetDatabase();
        var value = await db.StringGetDeleteAsync(BuildPendingTokensKey(flowId, stepId));
        if (value.IsNullOrEmpty) return null;
        try
        {
            return JsonSerializer.Deserialize<PendingOAuthTokens>((string)value!, JsonOpts);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Pending OAuth tokens for flow {FlowId} step {StepId} could not be deserialised.", LogValue.Safe(flowId), LogValue.Safe(stepId));
            return null;
        }
    }

    public async Task<bool> HasPendingTokensAsync(string flowId, string stepId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepId);
        var db = redis.GetDatabase();
        return await db.KeyExistsAsync(BuildPendingTokensKey(flowId, stepId));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "OAuth flow {FlowId} for plugin type {PluginTypeId}: built authorisation URL (PKCE={Pkce}, scopes={Scopes}).")]
    private static partial void LogOAuthFlowPluginTypeBuilt(ILogger logger, string flowId, string pluginTypeId, bool pkce, string scopes);
}

public sealed class OAuthStateBindingInput
{
    public required string FlowId { get; init; }
    public required string StepId { get; init; }
    public required string PluginTypeId { get; init; }
    public required Guid UserId { get; init; }
    public Guid PluginInstanceId { get; init; }
    public required string RedirectUri { get; init; }
    public required IReadOnlyCollection<string> GrantedHosts { get; init; }
}

public sealed record OAuthStateRecord
{
    public required string State { get; init; }
    public string? CodeVerifier { get; init; }
    public required string FlowId { get; init; }
    public required string StepId { get; init; }
    public Guid PluginInstanceId { get; init; }
    public required string PluginTypeId { get; init; }
    public required Guid UserId { get; init; }
    public required string TokenEndpoint { get; init; }
    public IReadOnlyList<string> GrantedHosts { get; init; } = [];
    public required string ClientId { get; init; }
    public required string ClientSecret { get; init; }
    public required IReadOnlyList<string> Scopes { get; init; }
    public required string ExpectedRedirectUri { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; init; }
}
