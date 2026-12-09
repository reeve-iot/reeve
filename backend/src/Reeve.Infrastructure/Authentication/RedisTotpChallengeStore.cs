using Reeve.Application.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Authentication;

public sealed class RedisTotpChallengeStore : ITotpChallengeStore
{
    internal const string KeyPrefix = "totp:challenge:";

    private static readonly TimeSpan Expiry = TotpChallengeStoreConstants.Expiry;
    private const int MaxAttempts = TotpChallengeStoreConstants.MaxAttempts;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly IDatabase db;
    private readonly ILogger<RedisTotpChallengeStore> logger;

    public RedisTotpChallengeStore(
        IConnectionMultiplexer redis,
        ILogger<RedisTotpChallengeStore> logger)
    {
        ArgumentNullException.ThrowIfNull(redis);
        this.db = redis.GetDatabase();
        this.logger = logger;
    }

    public string CreateChallenge(Guid userId, string primaryMethod, string? bindingChallenge = null, FederatedSessionLink? federation = null)
    {
        var tokenBytes = new byte[32];
        RandomNumberGenerator.Fill(tokenBytes);
        var token = Convert.ToBase64String(tokenBytes)
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

        var entry = new TotpChallengeEntry(userId, primaryMethod, 0, bindingChallenge, federation);
        var json = JsonSerializer.Serialize(entry, JsonOpts);
        db.StringSet(Key(token), json, Expiry);
        return token;
    }

    public TotpChallengeResolution? Resolve(string token)
    {
        var key = Key(token);
        var attemptsKey = AttemptsKey(token);
        RedisValue raw;
        long attempts;
        for (var round = 0; ; round++)
        {
            var transaction = db.CreateTransaction();
            transaction.AddCondition(Condition.KeyExists(key));
            var read = transaction.StringGetAsync(key);
            var counted = transaction.StringIncrementAsync(attemptsKey);
            _ = transaction.KeyExpireAsync(attemptsKey, Expiry, ExpireWhen.HasNoExpiry);
            if (transaction.Execute())
            {
                raw = read.Result;
                attempts = counted.Result;
                break;
            }

            if (round >= 4 || !db.KeyExists(key))
            {
                return null;
            }
        }

        if (attempts > MaxAttempts)
        {
            db.KeyDelete([key, attemptsKey]);
        }

        TotpChallengeEntry? entry;
        try
        {
            entry = raw.IsNullOrEmpty ? null : JsonSerializer.Deserialize<TotpChallengeEntry>(((string)raw)!, JsonOpts);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize TOTP challenge entry. Treating as expired.");
            Invalidate(token);
            return null;
        }

        if (entry is null)
        {
            return null;
        }

        return new TotpChallengeResolution(entry.UserId, entry.PrimaryMethod, RateLimitExceeded: attempts > MaxAttempts, entry.BindingChallenge, entry.Federation);
    }

    public TotpChallengeResolution? Peek(string token)
    {
        var raw = db.StringGet(Key(token));
        if (raw.IsNullOrEmpty)
        {
            return null;
        }

        try
        {
            var entry = JsonSerializer.Deserialize<TotpChallengeEntry>(((string)raw)!, JsonOpts);
            return entry is null
                ? null
                : new TotpChallengeResolution(entry.UserId, entry.PrimaryMethod, RateLimitExceeded: false, entry.BindingChallenge, entry.Federation);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize TOTP challenge entry on peek. Treating as expired.");
            return null;
        }
    }

    public bool Invalidate(string token)
    {
        var removed = db.KeyDelete(Key(token));
        db.KeyDelete(AttemptsKey(token), CommandFlags.FireAndForget);
        return removed;
    }

    internal static string Key(string token) => $"{KeyPrefix}{token}";

    internal static string AttemptsKey(string token) => $"totp:attempts:{token}";
}
