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

    public string CreateChallenge(Guid userId, string primaryMethod, string? bindingChallenge = null, FederatedSessionLink? federation = null)
    {
        var tokenBytes = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(tokenBytes);
        var token = Convert.ToBase64String(tokenBytes)
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

        var entry = new TotpChallengeEntry(userId, primaryMethod, 0, bindingChallenge, federation);
        _cache.Set(CacheKey(token), entry, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = Expiry,
            Priority = CacheItemPriority.Normal
        });

        return token;
    }

    public TotpChallengeResolution? Resolve(string token)
    {
        var key = CacheKey(token);
        lock (_gate)
        {
            return ResolveLocked(key);
        }
    }

    private TotpChallengeResolution? ResolveLocked(string key)
    {
        if (!_cache.TryGetValue(key, out TotpChallengeEntry? entry) || entry is null)
        {
            return null;
        }

        var attempts = entry.Attempts + 1;
        if (attempts > MaxAttempts)
        {
            _cache.Remove(key);
            return new TotpChallengeResolution(entry.UserId, entry.PrimaryMethod, RateLimitExceeded: true, entry.BindingChallenge, entry.Federation);
        }

        var updated = entry with { Attempts = attempts };
        _cache.Set(key, updated, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = Expiry,
            Priority = CacheItemPriority.Normal
        });

        return new TotpChallengeResolution(entry.UserId, entry.PrimaryMethod, RateLimitExceeded: false, entry.BindingChallenge, entry.Federation);
    }

    public TotpChallengeResolution? Peek(string token)
    {
        if (!_cache.TryGetValue(CacheKey(token), out TotpChallengeEntry? entry) || entry is null)
        {
            return null;
        }

        return new TotpChallengeResolution(entry.UserId, entry.PrimaryMethod, RateLimitExceeded: false, entry.BindingChallenge, entry.Federation);
    }

    public bool Invalidate(string token)
    {
        var key = CacheKey(token);
        lock (_gate)
        {
            var present = _cache.TryGetValue(key, out _);
            _cache.Remove(key);
            return present;
        }
    }

    private static string CacheKey(string token) => $"totp_challenge:{token}";
}
