using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication;

public interface ITotpChallengeStore
{
    Task<string> CreateChallengeAsync(
        Guid userId,
        string primaryMethod,
        string? bindingChallenge = null,
        FederatedSessionLink? federation = null,
        CancellationToken cancellationToken = default);

    Task<TotpChallengeResolution?> ResolveAsync(string token, CancellationToken cancellationToken = default);

    Task<TotpChallengeResolution?> PeekAsync(string token, CancellationToken cancellationToken = default);

    Task<bool> InvalidateAsync(string token, CancellationToken cancellationToken = default);
}

internal static class TotpChallengeStoreConstants
{
    public const int MaxAttempts = 5;

    public static readonly TimeSpan Expiry = TimeSpan.FromMinutes(5);
}

public sealed record TotpChallengeEntry(Guid UserId, string PrimaryMethod, string? BindingChallenge = null, FederatedSessionLink? Federation = null);

public sealed record TotpChallengeResolution(Guid UserId, string PrimaryMethod, bool RateLimitExceeded, string? BindingChallenge = null, FederatedSessionLink? Federation = null);
