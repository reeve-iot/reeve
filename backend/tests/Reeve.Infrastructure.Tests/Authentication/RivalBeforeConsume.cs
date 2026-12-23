using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Infrastructure.Tests.Authentication;

internal sealed class RivalBeforeConsume(ITotpChallengeStore inner, Func<Task> rival) : ITotpChallengeStore
{
    private int fired;

    public bool Fired => Volatile.Read(ref fired) == 1;

    public Task<string> CreateChallengeAsync(
        Guid userId,
        string primaryMethod,
        string? bindingChallenge = null,
        FederatedSessionLink? federation = null,
        CancellationToken cancellationToken = default) =>
        inner.CreateChallengeAsync(userId, primaryMethod, bindingChallenge, federation, cancellationToken);

    public Task<TotpChallengeResolution?> ResolveAsync(string token, CancellationToken cancellationToken = default) =>
        inner.ResolveAsync(token, cancellationToken);

    public Task<TotpChallengeResolution?> PeekAsync(string token, CancellationToken cancellationToken = default) =>
        inner.PeekAsync(token, cancellationToken);

    public async Task<bool> InvalidateAsync(string token, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref fired, 1) == 0)
        {
            await rival();
        }

        return await inner.InvalidateAsync(token, cancellationToken);
    }
}
