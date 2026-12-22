using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication.OneTime;

public sealed class TotpChallengeStore(IOneTimeTokens tokens) : ITotpChallengeStore
{
    private const string Purpose = "second-factor-challenge";

    public Task<string> CreateChallengeAsync(
        Guid userId,
        string primaryMethod,
        string? bindingChallenge = null,
        FederatedSessionLink? federation = null,
        CancellationToken cancellationToken = default) =>
        tokens.IssueAsync(
            Purpose,
            new TotpChallengeEntry(userId, primaryMethod, bindingChallenge, federation),
            TotpChallengeStoreConstants.Expiry,
            cancellationToken);

    public async Task<TotpChallengeResolution?> ResolveAsync(string token, CancellationToken cancellationToken = default)
    {
        var attempt = await tokens.AttemptAsync(Purpose, token, cancellationToken);
        if (attempt is null)
        {
            return null;
        }

        var exceeded = attempt.Attempts > TotpChallengeStoreConstants.MaxAttempts;
        if (exceeded)
        {
            await InvalidateAsync(token, cancellationToken);
        }

        return Resolution(attempt.Read<TotpChallengeEntry>(), exceeded);
    }

    public async Task<TotpChallengeResolution?> PeekAsync(string token, CancellationToken cancellationToken = default)
    {
        var entry = await tokens.PeekAsync<TotpChallengeEntry>(Purpose, token, cancellationToken);
        return entry is null ? null : Resolution(entry, rateLimitExceeded: false);
    }

    public async Task<bool> InvalidateAsync(string token, CancellationToken cancellationToken = default) =>
        await tokens.TakeAsync(Purpose, token, cancellationToken) is not null;

    private static TotpChallengeResolution Resolution(TotpChallengeEntry entry, bool rateLimitExceeded) =>
        new(entry.UserId, entry.PrimaryMethod, rateLimitExceeded, entry.BindingChallenge, entry.Federation);
}
