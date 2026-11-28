namespace Reeve.Application.Authentication;

public interface IOidcHandoffStore
{
    Task<string> IssueAsync(OidcHandoffTicket ticket, CancellationToken cancellationToken = default);

    Task<OidcHandoffTicket> ResolveAndConsumeAsync(string handoffToken, string bindingVerifier, CancellationToken cancellationToken = default);
}

public sealed record OidcHandoffTicket(
    Guid UserId,
    string BindingChallenge,
    Guid? OidcProviderId,
    string? IdpRefreshToken,
    DateTimeOffset? IdpAccessTokenExpiresAt,
    string? TotpChallengeToken = null,
    IReadOnlyList<string>? AvailableMethods = null);

public static class OidcHandoffDefaults
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);
}

public sealed class OidcHandoffInvalidException()
    : Exception("The native sign-in hand-off is invalid, expired, or has already been used.");
