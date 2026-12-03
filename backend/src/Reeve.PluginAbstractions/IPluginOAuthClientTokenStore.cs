namespace Reeve.PluginAbstractions;

/// <summary>OAuth 2.0 <b>client-side</b> token store: tokens this backend received from a third-party
/// provider.</summary>
public interface IPluginOAuthClientTokenStore
{
    /// <summary>Persist (insert or update) the token set for the given plugin instance. Implementations
    /// encrypt both tokens at rest with the same protector the plugin Sensitive config fields use.</summary>
    Task SaveAsync(Guid pluginInstanceId, OAuthClientTokenSet tokens, CancellationToken cancellationToken);

    /// <summary>Return the stored token set for the given plugin instance, or <c>null</c> if none.</summary>
    Task<OAuthClientTokenSet?> GetAsync(Guid pluginInstanceId, CancellationToken cancellationToken);

    /// <summary>Remove the token set for the given plugin instance.</summary>
    Task DeleteAsync(Guid pluginInstanceId, CancellationToken cancellationToken);

    /// <summary>Stream all stored token sets paired with their plugin instance id. Used by the refresh
    /// hosted service to find tokens nearing expiry.</summary>
    IAsyncEnumerable<(Guid PluginInstanceId, OAuthClientTokenSet Tokens)> ListAsync(CancellationToken cancellationToken);
}

/// <summary>An OAuth 2.0 client token set persisted per plugin instance. <c>RefreshToken</c> is null for
/// providers that issue none; <c>ScopeSpaceSeparated</c> is verbatim as the provider returned it.</summary>
public sealed record OAuthClientTokenSet(
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset ExpiresAt,
    string ScopeSpaceSeparated)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder
            .Append("AccessToken = ***")
            .Append(", RefreshToken = ").Append(RefreshToken is null ? "null" : "***")
            .Append(", ExpiresAt = ").Append(ExpiresAt)
            .Append(", ScopeSpaceSeparated = ").Append(ScopeSpaceSeparated);
        return true;
    }
}
