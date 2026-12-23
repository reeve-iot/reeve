using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Tests.Shared.Fakes;

public sealed class InMemoryWebAuthnChallengeStore : IWebAuthnChallengeStore
{
    private const string EnrollmentKeyPrefix = "webauthn_enrollment:";
    private const string AssertionKeyPrefix = "webauthn_assertion:";

    private readonly IMemoryCache cache;
    private readonly TimeSpan ttl;

    private readonly Lock gate = new();

    public InMemoryWebAuthnChallengeStore(IMemoryCache cache, IOptions<WebAuthnOptions> options)
    {
        this.cache = cache;
        this.ttl = TimeSpan.FromSeconds(options.Value.ChallengeTtlSeconds);
    }

    public Task<string> CreateEnrollmentChallengeAsync(Guid userId, string friendlyName, string optionsJson, CancellationToken cancellationToken = default)
    {
        var token = CreateOpaqueToken();
        var entry = new WebAuthnEnrollmentChallengeEntry(userId, friendlyName, optionsJson);
        cache.Set(EnrollmentKeyPrefix + token, entry, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = ttl,
            Priority = CacheItemPriority.Normal,
        });
        return Task.FromResult(token);
    }

    public Task<WebAuthnEnrollmentChallengeEntry?> ConsumeEnrollmentChallengeAsync(string token, CancellationToken cancellationToken = default)
    {
        var key = EnrollmentKeyPrefix + token;
        lock (gate)
        {
            if (!cache.TryGetValue(key, out WebAuthnEnrollmentChallengeEntry? entry) || entry is null)
            {
                return Task.FromResult<WebAuthnEnrollmentChallengeEntry?>(null);
            }

            cache.Remove(key);
            return Task.FromResult<WebAuthnEnrollmentChallengeEntry?>(entry);
        }
    }

    public Task CreateAssertionChallengeAsync(string parentTotpChallengeToken, Guid userId, string primaryMethod, string optionsJson, CancellationToken cancellationToken = default)
    {
        var entry = new WebAuthnAssertionChallengeEntry(userId, primaryMethod, optionsJson);
        cache.Set(AssertionKeyPrefix + parentTotpChallengeToken, entry, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = ttl,
            Priority = CacheItemPriority.Normal,
        });
        return Task.CompletedTask;
    }

    public Task<WebAuthnAssertionChallengeEntry?> ConsumeAssertionChallengeAsync(string parentTotpChallengeToken, CancellationToken cancellationToken = default)
    {
        var key = AssertionKeyPrefix + parentTotpChallengeToken;
        lock (gate)
        {
            if (!cache.TryGetValue(key, out WebAuthnAssertionChallengeEntry? entry) || entry is null)
            {
                return Task.FromResult<WebAuthnAssertionChallengeEntry?>(null);
            }

            cache.Remove(key);
            return Task.FromResult<WebAuthnAssertionChallengeEntry?>(entry);
        }
    }

    private static string CreateOpaqueToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}
