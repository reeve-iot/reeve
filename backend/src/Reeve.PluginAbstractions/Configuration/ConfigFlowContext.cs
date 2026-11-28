namespace Reeve.PluginAbstractions.Configuration;

/// <summary>Contextual data for a plugin's <see cref="IConfigFlowFactory.SubmitAsync"/> call. Prior-step answers
/// are decrypted only for the duration of that call and never persisted in that form.</summary>
public sealed class ConfigFlowContext
{
    /// <summary>The unique identifier for this config flow session — 16 random bytes, base64url-encoded.</summary>
    public required string FlowId { get; init; }

    /// <summary>The user who started this config flow.</summary>
    public required Guid UserId { get; init; }

    /// <summary>The plugin type identifier that owns this flow.</summary>
    public required string PluginTypeId { get; init; }

    /// <summary>Decrypted prior-step answers, keyed by step id then field name. Valid only during the
    /// <c>SubmitAsync</c> invocation — do not store references, and edits are not persisted.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> PriorStepAnswers { get; init; }

    /// <summary>Host services with the same grant a running instance gets. Once <c>SubmitAsync</c> returns, the cache, HTTP clients,
    /// MQTT and feed subscriptions are released; the audit sink and logger stay usable.</summary>
    public required IPluginHostServices HostServices { get; init; }

    /// <summary>The freshly-acquired OAuth tokens after a successful popup callback, so the plugin can call
    /// provider APIs before deciding to finish. Null on non-OAuth2 steps and before the callback completes.</summary>
    public OAuthCallbackResult? OAuth { get; init; }

    /// <summary>The pre-allocated id the orchestrator will use as the <c>PluginInstance.Id</c> on finish.
    /// Non-null once an OAuth2 step has been emitted in this flow.</summary>
    public Guid? PendingPluginInstanceId { get; init; }
}

/// <summary>The result of a successful OAuth 2.0 callback. Tokens are plaintext and valid only within the call —
/// do not store references; the orchestrator persists them automatically on finish.</summary>
public sealed record OAuthCallbackResult(
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset ExpiresAtUtc,
    string Scope);
