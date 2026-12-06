using System.Text.Json;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Authentication;

public sealed class RedisSessionStore(IConnectionMultiplexer redis, IOptions<RedisOptions> options, IHubCredentialRevocationNotifier revocations) : ISessionStore
{
    private readonly IDatabase _db = redis.GetDatabase();
    private readonly RedisOptions _options = options.Value;

    private static string GetSessionKey(string sessionId) => $"reeve:session:{sessionId}";
    private static string GetUserSessionsKey(Guid userId) => $"reeve:user:{userId}:sessions";

    private const int CompareAndSetAttempts = 3;

    private static StoredSession? Deserialize(RedisValue json) =>
        JsonSerializer.Deserialize(((ReadOnlyMemory<byte>)json).Span, SessionJsonContext.Default.StoredSession);

    private static byte[] Serialize(StoredSession session) =>
        JsonSerializer.SerializeToUtf8Bytes(session, SessionJsonContext.Default.StoredSession);

    public async Task<string> CreateSessionAsync(
        Guid userId,
        Reeve.Contracts.CurrentUserResponse user,
        Guid? oidcProviderId = null,
        string? idpRefreshToken = null,
        DateTimeOffset? idpAccessTokenExpiresAt = null,
        CancellationToken cancellationToken = default)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        var session = new StoredSession(userId, user, DateTimeOffset.UtcNow, oidcProviderId, idpRefreshToken, idpAccessTokenExpiresAt);
        var json = Serialize(session);

        var sessionKey = GetSessionKey(sessionId);
        var userSessionsKey = GetUserSessionsKey(userId);

        var ttl = TimeSpan.FromDays(_options.SessionLifetimeDays);

        var transaction = _db.CreateTransaction();
        _ = transaction.StringSetAsync(sessionKey, json, new Expiration(ttl));
        _ = transaction.SetAddAsync(userSessionsKey, sessionId);
        _ = transaction.KeyExpireAsync(userSessionsKey, ttl);

        await transaction.ExecuteAsync();

        return sessionId;
    }

    public async Task<bool> ReplaceIdpRefreshTokenAsync(
        string sessionId,
        string spentToken,
        string rotatedToken,
        CancellationToken cancellationToken = default)
    {
        var sessionKey = GetSessionKey(sessionId);
        for (var attempt = 0; attempt < CompareAndSetAttempts; attempt++)
        {
            var json = await _db.StringGetAsync(sessionKey);
            if (json.IsNull || Deserialize(json) is not { } session
                || !string.Equals(session.IdpRefreshToken, spentToken, StringComparison.Ordinal))
            {
                return false;
            }

            var transaction = _db.CreateTransaction();
            transaction.AddCondition(Condition.StringEqual(sessionKey, json));
            _ = transaction.StringSetAsync(sessionKey, Serialize(session with { IdpRefreshToken = rotatedToken }), Expiration.KeepTtl);
            if (await transaction.ExecuteAsync())
            {
                return true;
            }
        }

        return false;
    }

    public async Task<bool> WriteIdpRefreshAsync(
        string sessionId,
        string expectedRefreshToken,
        Reeve.Contracts.CurrentUserResponse user,
        string? idpRefreshToken,
        DateTimeOffset? idpAccessTokenExpiresAt,
        DateTimeOffset lastOidcRoleSyncAt,
        CancellationToken cancellationToken = default)
    {
        var sessionKey = GetSessionKey(sessionId);
        for (var attempt = 0; attempt < CompareAndSetAttempts; attempt++)
        {
            var json = await _db.StringGetAsync(sessionKey);
            if (json.IsNull || Deserialize(json) is not { } session
                || !string.Equals(session.IdpRefreshToken, expectedRefreshToken, StringComparison.Ordinal))
            {
                return false;
            }

            var updatedSession = session with
            {
                User = user,
                IdpRefreshToken = idpRefreshToken,
                IdpAccessTokenExpiresAt = idpAccessTokenExpiresAt,
                LastOidcRoleSyncAt = lastOidcRoleSyncAt
            };

            var transaction = _db.CreateTransaction();
            transaction.AddCondition(Condition.StringEqual(sessionKey, json));
            _ = transaction.StringSetAsync(sessionKey, Serialize(updatedSession), Expiration.KeepTtl);
            if (await transaction.ExecuteAsync())
            {
                return true;
            }
        }

        return false;
    }

    public async Task<bool> ReplaceSessionUserAsync(string sessionId, Reeve.Contracts.CurrentUserResponse user, CancellationToken cancellationToken = default)
    {
        var sessionKey = GetSessionKey(sessionId);
        for (var attempt = 0; attempt < CompareAndSetAttempts; attempt++)
        {
            var json = await _db.StringGetAsync(sessionKey);
            if (json.IsNull || Deserialize(json) is not { } session)
            {
                return false;
            }

            var transaction = _db.CreateTransaction();
            transaction.AddCondition(Condition.StringEqual(sessionKey, json));
            _ = transaction.StringSetAsync(sessionKey, Serialize(session with { User = user }), Expiration.KeepTtl);
            if (await transaction.ExecuteAsync())
            {
                return true;
            }
        }

        return false;
    }

    public async Task<bool> DeleteSessionIfRefreshTokenAsync(string sessionId, string refreshToken, CancellationToken cancellationToken = default)
    {
        var sessionKey = GetSessionKey(sessionId);
        for (var attempt = 0; attempt < CompareAndSetAttempts; attempt++)
        {
            var json = await _db.StringGetAsync(sessionKey);
            if (json.IsNull || Deserialize(json) is not { } session
                || !string.Equals(session.IdpRefreshToken, refreshToken, StringComparison.Ordinal))
            {
                return false;
            }

            var transaction = _db.CreateTransaction();
            transaction.AddCondition(Condition.StringEqual(sessionKey, json));
            _ = transaction.KeyDeleteAsync(sessionKey);
            _ = transaction.SetRemoveAsync(GetUserSessionsKey(session.UserId), sessionId);
            if (await transaction.ExecuteAsync())
            {
                await revocations.RevokeCredentialAsync(HubCredentialKind.Session, sessionId, cancellationToken);
                return true;
            }
        }

        return false;
    }

    public async Task<StoredSession?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var json = await _db.StringGetAsync(GetSessionKey(sessionId));
        return json.IsNull ? null : Deserialize(json);
    }

    public async Task<SessionReadResult> GetSessionReadResultAsync(IReadOnlyCollection<string> sessionIds, CancellationToken cancellationToken = default)
    {
        if (sessionIds.Count == 0) return new SessionReadResult(new Dictionary<string, StoredSession>(), new HashSet<string>(StringComparer.Ordinal));
        var batch = _db.CreateBatch();
        var reads = sessionIds.Distinct(StringComparer.Ordinal).ToDictionary(id => id, id => batch.StringGetAsync(GetSessionKey(id)), StringComparer.Ordinal);
        batch.Execute();
        var result = new Dictionary<string, StoredSession>(StringComparer.Ordinal);
        var unreadable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, read) in reads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var value = await read;
                if (value.IsNull) continue;
                if (Deserialize(value) is { } session) result[id] = session;
                else unreadable.Add(id);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (JsonException) { unreadable.Add(id); }
            catch (RedisException) { throw; }
            catch (TimeoutException) { throw; }
        }
        return new SessionReadResult(result, unreadable);
    }

    public async Task DeleteSessionAsync(string sessionId, Guid userId, CancellationToken cancellationToken = default)
    {
        var sessionKey = GetSessionKey(sessionId);
        var userSessionsKey = GetUserSessionsKey(userId);

        var transaction = _db.CreateTransaction();
        _ = transaction.KeyDeleteAsync(sessionKey);
        _ = transaction.SetRemoveAsync(userSessionsKey, sessionId);

        if (await transaction.ExecuteAsync())
            await revocations.RevokeCredentialAsync(HubCredentialKind.Session, sessionId, cancellationToken);
    }

    public async Task DeleteAllUserSessionsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var userSessionsKey = GetUserSessionsKey(userId);
        var storedSessionIds = await _db.SetMembersAsync(userSessionsKey);

        var transaction = _db.CreateTransaction();
        var sessionIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sessionId in storedSessionIds)
        {
            var storedId = sessionId.ToString();
            sessionIds.Add(storedId);
            _ = transaction.KeyDeleteAsync(GetSessionKey(storedId));
        }
        _ = transaction.KeyDeleteAsync(userSessionsKey);

        if (!await transaction.ExecuteAsync()) return;
        if (sessionIds.Count != 0)
            await revocations.RevokeCredentialsAsync(HubCredentialKind.Session, sessionIds.ToArray(), cancellationToken);
    }

    public async Task RefreshSessionTtlAsync(string sessionId, Guid userId, CancellationToken cancellationToken = default)
    {
        var ttl = TimeSpan.FromDays(_options.SessionLifetimeDays);
        var transaction = _db.CreateTransaction();
        _ = transaction.KeyExpireAsync(GetSessionKey(sessionId), ttl);
        _ = transaction.KeyExpireAsync(GetUserSessionsKey(userId), ttl);

        await transaction.ExecuteAsync();
    }
}
