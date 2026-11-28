namespace Reeve.PluginAbstractions.Configuration;

/// <summary>Typed declaration of an OAuth 2.0 client step (outgoing — Reeve is the client logging into a
/// third-party provider). The host owns PKCE, state, callback and token exchange; see docs/development/plugin-authoring.md. <see cref="ClientSecret"/> is server-only, never serialised to the browser.</summary>
public sealed record OAuth2StepDefinition(
    Uri AuthorizationEndpoint,
    Uri TokenEndpoint,
    string ClientId,
    string ClientSecret,
    IReadOnlyList<string> Scopes,
    bool Pkce = true,
    IReadOnlyDictionary<string, string>? AdditionalAuthParams = null);
