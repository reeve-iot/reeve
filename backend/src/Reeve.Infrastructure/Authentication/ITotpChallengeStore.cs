using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication;

public interface ITotpChallengeStore
{
    string CreateChallenge(Guid userId, string primaryMethod, string? bindingChallenge = null, FederatedSessionLink? federation = null);

    TotpChallengeResolution? Resolve(string token);

    TotpChallengeResolution? Peek(string token);

    bool Invalidate(string token);
}

internal static class TotpChallengeStoreConstants
{
    public const int MaxAttempts = 5;

    public static readonly TimeSpan Expiry = TimeSpan.FromMinutes(5);
}

public sealed record TotpChallengeEntry(Guid UserId, string PrimaryMethod, int Attempts, string? BindingChallenge = null, FederatedSessionLink? Federation = null);

public sealed record TotpChallengeResolution(Guid UserId, string PrimaryMethod, bool RateLimitExceeded, string? BindingChallenge = null, FederatedSessionLink? Federation = null);
