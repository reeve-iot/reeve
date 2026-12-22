namespace Reeve.Domain.Entities;

public sealed class UserSession
{
    public required string Key { get; init; }

    public required Guid UserId { get; init; }

    public required string UserName { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset ExpiresAt { get; set; }

    public Guid? OidcProviderId { get; init; }

    public string? IdpRefreshTokenProtected { get; set; }

    public DateTimeOffset? IdpAccessTokenExpiresAt { get; set; }

    public DateTimeOffset? LastOidcRoleSyncAt { get; set; }
}
