using Reeve.Application.Authentication;
using Microsoft.Extensions.Caching.Memory;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Tests.Shared.Fakes;

public sealed class InMemoryTotpChallengeStore : ITotpChallengeStore
{
    private const int MaxAttempts = TotpChallengeStoreConstants.MaxAttempts;
    private static readonly TimeSpan Expiry = TotpChallengeStoreConstants.Expiry;

    private readonly IMemoryCache _cache;

    private readonly Lock _gate = new();

    public InMemoryTotpChallengeStore(IMemoryCache cache)
    {
        _cache = cache;
    }

    public Task<string> CreateChallengeAsync(Guid userId, string primaryMethod, string? bindingChallenge = null, FederatedSessionLink? federation = null, CancellationToken cancellationToken = default)
    {
        var tokenBytes = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(tokenBytes);
        var token = Convert.ToBase64String(tokenBytes)
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

        var entry = new CountedChallenge(new TotpChallengeEntry(userId, primaryMethod, bindingChallenge, federation), 0);
        _cache.Set(CacheKey(token), entry, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = Expiry,
            Priority = CacheItemPriority.Normal
        });

        return Task.FromResult(token);
    }

    public Task<TotpChallengeResolution?> ResolveAsync(string token, CancellationToken cancellationToken = default)
    {
        var key = CacheKey(token);
        lock (_gate)
        {
            return Task.FromResult(ResolveLocked(key));
        }
    }

    private TotpChallengeResolution? ResolveLocked(string key)
    {
        if (!_cache.TryGetValue(key, out CountedChallenge? counted) || counted is null)
        {
            return null;
        }

        var attempts = counted.Attempts + 1;
        if (attempts > MaxAttempts)
        {
            _cache.Remove(key);
            return Resolution(counted.Entry, rateLimitExceeded: true);
        }

        var updated = counted with { Attempts = attempts };
        _cache.Set(key, updated, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = Expiry,
            Priority = CacheItemPriority.Normal
        });

        return Resolution(counted.Entry, rateLimitExceeded: false);
    }

    public Task<TotpChallengeResolution?> PeekAsync(string token, CancellationToken cancellationToken = default)
    {
        var counted = _cache.Get<CountedChallenge>(CacheKey(token));
        return Task.FromResult(counted is null ? null : Resolution(counted.Entry, rateLimitExceeded: false));
    }

    public Task<bool> InvalidateAsync(string token, CancellationToken cancellationToken = default)
    {
        var key = CacheKey(token);
        lock (_gate)
        {
            var present = _cache.TryGetValue(key, out _);
            _cache.Remove(key);
            return Task.FromResult(present);
        }
    }

    private static TotpChallengeResolution Resolution(TotpChallengeEntry entry, bool rateLimitExceeded) =>
        new(entry.UserId, entry.PrimaryMethod, rateLimitExceeded, entry.BindingChallenge, entry.Federation);

    private sealed record CountedChallenge(TotpChallengeEntry Entry, int Attempts);

    private static string CacheKey(string token) => $"totp_challenge:{token}";
}
