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

    public string CreateEnrollmentChallenge(Guid userId, string friendlyName, string optionsJson)
    {
        var token = CreateOpaqueToken();
        var entry = new WebAuthnEnrollmentChallengeEntry(userId, friendlyName, optionsJson);
        cache.Set(EnrollmentKeyPrefix + token, entry, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = ttl,
            Priority = CacheItemPriority.Normal,
        });
        return token;
    }

    public WebAuthnEnrollmentChallengeEntry? ConsumeEnrollmentChallenge(string token)
    {
        var key = EnrollmentKeyPrefix + token;
        lock (gate)
        {
            if (!cache.TryGetValue(key, out WebAuthnEnrollmentChallengeEntry? entry) || entry is null)
            {
                return null;
            }

            cache.Remove(key);
            return entry;
        }
    }

    public string CreateAssertionChallenge(string parentTotpChallengeToken, Guid userId, string primaryMethod, string optionsJson)
    {
        var entry = new WebAuthnAssertionChallengeEntry(parentTotpChallengeToken, userId, primaryMethod, optionsJson);
        cache.Set(AssertionKeyPrefix + parentTotpChallengeToken, entry, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = ttl,
            Priority = CacheItemPriority.Normal,
        });
        return parentTotpChallengeToken;
    }

    public WebAuthnAssertionChallengeEntry? ConsumeAssertionChallenge(string parentTotpChallengeToken)
    {
        var key = AssertionKeyPrefix + parentTotpChallengeToken;
        lock (gate)
        {
            if (!cache.TryGetValue(key, out WebAuthnAssertionChallengeEntry? entry) || entry is null)
            {
                return null;
            }

            cache.Remove(key);
            return entry;
        }
    }

    private static string CreateOpaqueToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}
