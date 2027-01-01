using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authentication.Sessions;

public sealed partial class PostgresSessionStore : ISessionStore, IDisposable
{
    internal static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan KeptFor = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan WaitWithCopy = TimeSpan.FromSeconds(5);

    private const int ExpiredRowsPerSignIn = 500;

    private readonly ConcurrentDictionary<string, SessionCopy> copies = new(StringComparer.Ordinal);
    private readonly IServiceScopeFactory scopes;
    private readonly SessionTokenProtector tokenProtector;
    private readonly IHubCredentialRevocationNotifier revocations;
    private readonly TimeProvider time;
    private readonly ILogger<PostgresSessionStore> logger;
    private readonly TimeSpan lifetime;
    private readonly IDisposable subscription;
    private long dropCount;
    private long nextSweepTicks;

    public PostgresSessionStore(
        IServiceScopeFactory scopes,
        SessionTokenProtector tokenProtector,
        IHubCredentialRevocationNotifier revocations,
        IClusterBus bus,
        IOptions<SessionOptions> options,
        TimeProvider time,
        ILogger<PostgresSessionStore> logger)
    {
        this.scopes = scopes;
        this.tokenProtector = tokenProtector;
        this.revocations = revocations;
        this.time = time;
        this.logger = logger;
        lifetime = TimeSpan.FromDays(options.Value.LifetimeDays);
        subscription = bus.Subscribe<HubRevocationHint>(ClusterChannels.HubCredentialRevoked, (hint, _) =>
        {
            DropRevoked(hint);
            return Task.CompletedTask;
        });
    }

    internal int CopyCount => copies.Count;

    public void Dispose() => subscription.Dispose();

    public async Task<string> CreateSessionAsync(
        Guid userId,
        CurrentUserResponse user,
        Guid? oidcProviderId = null,
        string? idpRefreshToken = null,
        DateTimeOffset? idpAccessTokenExpiresAt = null,
        CancellationToken cancellationToken = default)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        var key = SessionKeys.Of(sessionId);
        var protectedToken = idpRefreshToken is null ? null : tokenProtector.Protect(idpRefreshToken);
        var now = time.GetUtcNow();
        var expiresAt = now + lifetime;

        await using var scope = scopes.CreateAsyncScope();
        await DatabaseOf(scope).Database.ExecuteSqlAsync($"""
            WITH expired AS (
                SELECT "Key" FROM auth.user_sessions
                WHERE "ExpiresAt" <= {now}
                LIMIT {ExpiredRowsPerSignIn}
                FOR UPDATE SKIP LOCKED
            ), removed AS (
                DELETE FROM auth.user_sessions AS session USING expired
                WHERE session."Key" = expired."Key"
            )
            INSERT INTO auth.user_sessions
                ("Key", "UserId", "UserName", "CreatedAt", "ExpiresAt", "OidcProviderId", "IdpRefreshTokenProtected", "IdpAccessTokenExpiresAt")
            VALUES ({key}, {userId}, {user.UserName}, {now}, {expiresAt}, {oidcProviderId}, {protectedToken}, {idpAccessTokenExpiresAt})
            """, cancellationToken);

        return sessionId;
    }

    public async Task<StoredSession?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var key = SessionKeys.Of(sessionId);
        var now = time.GetUtcNow();
        if (copies.TryGetValue(key, out var copy) && now < copy.FreshUntil)
        {
            return now < copy.Session.ExpiresAt ? copy.Session : null;
        }

        return copy is null
            ? await ReadAndKeepAsync(sessionId, key, now, copy, cancellationToken)
            : await ReadAndKeepAsync(sessionId, key, now, copy, CancellationToken.None).WaitAsync(cancellationToken);
    }

    public async Task DeleteSessionAsync(string sessionId, Guid userId, CancellationToken cancellationToken = default)
    {
        var key = SessionKeys.Of(sessionId);
        await using (var scope = scopes.CreateAsyncScope())
        {
            await DatabaseOf(scope).UserSessions
                .Where(row => row.Key == key && row.UserId == userId)
                .ExecuteDeleteAsync(cancellationToken);
        }

        Drop([key]);
        await revocations.RevokeCredentialAsync(HubCredentialKind.Session, sessionId, CancellationToken.None);
    }

    internal async Task<bool> DeleteRefusedSessionAsync(string key, string refusedTokenProtected)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            var deleted = await DatabaseOf(scope).UserSessions
                .Where(row => row.Key == key && row.IdpRefreshTokenProtected == refusedTokenProtected)
                .ExecuteDeleteAsync();
            if (deleted == 0)
            {
                return false;
            }
        }

        Drop([key]);
        await revocations.RevokeSessionAsync(key);
        return true;
    }

    public async Task DeleteAllUserSessionsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            await UserSessionRows.DeleteAsync(DatabaseOf(scope), userId, cancellationToken);
        }

        await AnnounceUserSessionsEndedAsync(userId);
    }

    public Task AnnounceUserSessionsEndedAsync(Guid userId)
    {
        DropUser(userId);
        return revocations.RevokeUserAsync(userId, CancellationToken.None);
    }

    public async Task<bool> SlideSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var key = SessionKeys.Of(sessionId);
        var now = time.GetUtcNow();
        var expiresAt = now + lifetime;
        ClaimSlide(key, expiresAt);

        await using var scope = scopes.CreateAsyncScope();
        var slid = await DatabaseOf(scope).UserSessions
            .Where(row => row.Key == key && row.ExpiresAt > now)
            .ExecuteUpdateAsync(row => row.SetProperty(session => session.ExpiresAt, expiresAt), cancellationToken);
        if (slid == 0)
        {
            Drop([key]);
        }

        return slid != 0;
    }

    private static ReeveDbContext DatabaseOf(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

    private static StoredSession SessionOf(UserSession row) =>
        new(row.UserId, row.UserName, row.CreatedAt, row.ExpiresAt, row.OidcProviderId, row.LastOidcRoleSyncAt);

    private static DateTimeOffset Earlier(DateTimeOffset left, DateTimeOffset right) => left < right ? left : right;

    private async Task<StoredSession?> ReadAndKeepAsync(
        string sessionId, string key, DateTimeOffset now, SessionCopy? copy, CancellationToken cancellationToken)
    {
        var dropsBeforeRead = Volatile.Read(ref dropCount);
        StoredSession? session;
        try
        {
            var read = ReadUsableAsync(key, now, hasCopy: copy is not null, cancellationToken);
            session = await (copy is null ? read : read.WaitAsync(WaitWithCopy, cancellationToken));
        }
        catch (Exception exception) when (copy is not null && now < copy.KeptUntil && now < copy.Session.ExpiresAt
            && (exception is TimeoutException || DatabaseContention.IsDatabaseOutage(exception)))
        {
            LogServedFromCopy(logger, exception, SessionIdFingerprint.Of(sessionId));
            copies.TryUpdate(key, copy with { FreshUntil = Earlier(time.GetUtcNow() + FreshFor, copy.KeptUntil) }, copy);
            return copy.Session;
        }

        if (session is null)
        {
            copies.TryRemove(key, out _);
            return null;
        }

        Keep(key, session, now, dropsBeforeRead);
        return session;
    }

    private async Task<StoredSession?> ReadUsableAsync(string key, DateTimeOffset now, bool hasCopy, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = DatabaseOf(scope);
        if (hasCopy)
        {
            db.Database.SetCommandTimeout(WaitWithCopy);
        }

        var found = await db.UserSessions.AsNoTracking()
            .Where(row => row.Key == key && row.ExpiresAt > now)
            .Join(db.Users, row => row.UserId, user => user.Id, (row, user) => new { Row = row, user.Status })
            .SingleOrDefaultAsync(cancellationToken);
        if (found is null)
        {
            return null;
        }

        if (found.Status == UserStatus.Active)
        {
            return SessionOf(found.Row);
        }

        await DeleteAllUserSessionsAsync(found.Row.UserId, cancellationToken);
        return null;
    }

    private void ClaimSlide(string key, DateTimeOffset expiresAt)
    {
        if (copies.TryGetValue(key, out var copy))
        {
            copies.TryUpdate(key, copy with { Session = copy.Session with { ExpiresAt = expiresAt } }, copy);
        }
    }

    private void Keep(string key, StoredSession session, DateTimeOffset readAt, long dropsBeforeRead)
    {
        SweepOutdated(readAt);
        copies[key] = new SessionCopy(session, readAt + FreshFor, readAt + KeptFor);
        if (Interlocked.Read(ref dropCount) != dropsBeforeRead)
        {
            copies.TryRemove(key, out _);
        }
    }

    private void SweepOutdated(DateTimeOffset now)
    {
        var due = Interlocked.Read(ref nextSweepTicks);
        if (now.UtcTicks < due
            || Interlocked.CompareExchange(ref nextSweepTicks, (now + KeptFor).UtcTicks, due) != due)
        {
            return;
        }

        Remove(copies.Where(entry => entry.Value.KeptUntil <= now).Select(entry => entry.Key));
    }

    private void DropRevoked(HubRevocationHint hint)
    {
        if (hint.UserId is { } userId)
        {
            DropUser(userId);
        }
        else if (hint.Kind == HubCredentialKind.Session)
        {
            Drop(hint.CredentialIds ?? (hint.CredentialId is { } key ? [key] : []));
        }
    }

    private void DropUser(Guid userId) =>
        Drop(copies.Where(entry => entry.Value.Session.UserId == userId).Select(entry => entry.Key));

    private void Drop(IEnumerable<string> keys)
    {
        Interlocked.Increment(ref dropCount);
        Remove(keys);
    }

    private void Remove(IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            copies.TryRemove(key, out _);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Session {SessionFingerprint} is served from memory: the database does not answer.")]
    private static partial void LogServedFromCopy(ILogger logger, Exception exception, string sessionFingerprint);

    private sealed record SessionCopy(StoredSession Session, DateTimeOffset FreshUntil, DateTimeOffset KeptUntil);
}
