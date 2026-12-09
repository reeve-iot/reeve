using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Authentication;

public sealed class RedisWebAuthnChallengeStore : IWebAuthnChallengeStore
{
    internal const string EnrollmentKeyPrefix = "webauthn:enrollment:";
    internal const string AssertionKeyPrefix = "webauthn:assertion:";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly IDatabase db;
    private readonly TimeSpan ttl;
    private readonly ILogger<RedisWebAuthnChallengeStore> logger;

    public RedisWebAuthnChallengeStore(
        IConnectionMultiplexer redis,
        IOptions<WebAuthnOptions> options,
        ILogger<RedisWebAuthnChallengeStore> logger)
    {
        ArgumentNullException.ThrowIfNull(redis);
        this.db = redis.GetDatabase();
        this.ttl = TimeSpan.FromSeconds(options.Value.ChallengeTtlSeconds);
        this.logger = logger;
    }

    public string CreateEnrollmentChallenge(Guid userId, string friendlyName, string optionsJson)
    {
        var token = CreateOpaqueToken();
        var entry = new WebAuthnEnrollmentChallengeEntry(userId, friendlyName, optionsJson);
        db.StringSet(EnrollmentKeyPrefix + token, JsonSerializer.Serialize(entry, JsonOpts), ttl);
        return token;
    }

    public WebAuthnEnrollmentChallengeEntry? ConsumeEnrollmentChallenge(string token)
        => ConsumeSingleShot<WebAuthnEnrollmentChallengeEntry>(EnrollmentKeyPrefix + token);

    public string CreateAssertionChallenge(string parentTotpChallengeToken, Guid userId, string primaryMethod, string optionsJson)
    {
        var entry = new WebAuthnAssertionChallengeEntry(parentTotpChallengeToken, userId, primaryMethod, optionsJson);
        db.StringSet(AssertionKeyPrefix + parentTotpChallengeToken, JsonSerializer.Serialize(entry, JsonOpts), ttl);
        return parentTotpChallengeToken;
    }

    public WebAuthnAssertionChallengeEntry? ConsumeAssertionChallenge(string parentTotpChallengeToken)
        => ConsumeSingleShot<WebAuthnAssertionChallengeEntry>(AssertionKeyPrefix + parentTotpChallengeToken);

    private T? ConsumeSingleShot<T>(string key) where T : class
    {
        var raw = db.StringGetDelete(key);
        if (raw.IsNullOrEmpty)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(((string)raw)!, JsonOpts);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize WebAuthn challenge entry. Treating as expired.");
            return null;
        }
    }

    private static string CreateOpaqueToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}
