namespace Reeve.Domain.Entities;

public sealed class OAuthClientTokenRecord
{
    private OAuthClientTokenRecord()
    {
    }

    public OAuthClientTokenRecord(
        Guid pluginInstanceId,
        string accessTokenEncrypted,
        string? refreshTokenEncrypted,
        DateTimeOffset expiresAt,
        string scopeSpaceSeparated,
        DateTimeOffset updatedAtUtc)
    {
        if (pluginInstanceId == Guid.Empty)
        {
            throw new ArgumentException("Plugin instance id is required.", nameof(pluginInstanceId));
        }
        PluginInstanceId = pluginInstanceId;
        AccessTokenEncrypted = accessTokenEncrypted ?? throw new ArgumentNullException(nameof(accessTokenEncrypted));
        RefreshTokenEncrypted = refreshTokenEncrypted;
        ExpiresAt = expiresAt;
        ScopeSpaceSeparated = scopeSpaceSeparated ?? string.Empty;
        UpdatedAtUtc = updatedAtUtc;
    }

    public Guid PluginInstanceId { get; private set; }

    public string AccessTokenEncrypted { get; private set; } = null!;

    public string? RefreshTokenEncrypted { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    public string ScopeSpaceSeparated { get; private set; } = null!;

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void Update(string accessTokenEncrypted, string? refreshTokenEncrypted, DateTimeOffset expiresAt,
        string scopeSpaceSeparated, DateTimeOffset updatedAtUtc, bool preserveRefreshTokenIfNull = true)
    {
        AccessTokenEncrypted = accessTokenEncrypted ?? throw new ArgumentNullException(nameof(accessTokenEncrypted));
        if (refreshTokenEncrypted is not null)
        {
            RefreshTokenEncrypted = refreshTokenEncrypted;
        }
        else if (!preserveRefreshTokenIfNull)
        {
            RefreshTokenEncrypted = null;
        }
        ExpiresAt = expiresAt;
        ScopeSpaceSeparated = scopeSpaceSeparated ?? string.Empty;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void ClearRefreshToken(DateTimeOffset updatedAtUtc)
    {
        RefreshTokenEncrypted = null;
        UpdatedAtUtc = updatedAtUtc;
    }
}
