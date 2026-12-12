namespace Reeve.Api.Hubs;

using Microsoft.Extensions.Options;
using Reeve.Application.Authentication;

public sealed class HubCredentialRevalidationOptions
{
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(60);
}

public sealed class HubCredentialRevalidationHostedService(
    IServiceScopeFactory scopeFactory,
    IOptions<HubCredentialRevalidationOptions> options,
    TimeProvider timeProvider,
    ILogger<HubCredentialRevalidationHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var tick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timer = timeProvider.CreateTimer(_ => tick.TrySetResult(), null, options.Value.Interval, Timeout.InfiniteTimeSpan);
            using var cancellation = stoppingToken.Register(() => tick.TrySetCanceled(stoppingToken));
            try { await tick.Task; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<HubCredentialRevalidationService>().RunTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception) { logger.LogError("Hub credential revalidation scheduler tick failed ({ExceptionType}).", exception.GetType().Name); }
        }
    }
}

public enum CredentialAuthorityVerdict { Valid, Revoked, Unverified }

public interface IHubCredentialStateSource
{
    Task<SessionReadResult> ReadSessionsAsync(IReadOnlyCollection<string> sessionIds, CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<string, CredentialAuthorityVerdict>> ReadDatabaseAsync(
        IReadOnlyList<(string ConnectionId, HubCredential Credential)> connections,
        CancellationToken cancellationToken);
}

public sealed class HubCredentialRevalidationService(
    CredentialConnectionRegistry registry,
    IHubCredentialStateSource source,
    IOptions<HubCredentialRevalidationOptions> options,
    TimeProvider timeProvider,
    ILogger<HubCredentialRevalidationService> logger)
{
    public async Task RunTickAsync(CancellationToken cancellationToken = default)
    {
        var connections = registry.Snapshot();
        if (connections.Count == 0) return;
        var now = timeProvider.GetUtcNow();
        var (sessions, sessionReadFailed) = await ReadSessionsAsync(connections, cancellationToken);
        var (database, databaseReadFailed) = await ReadDatabaseAsync(connections, cancellationToken);

        var unverifiedAborts = 0;
        var oldestUnverifiedAge = TimeSpan.Zero;
        foreach (var (connectionId, credential, sessionStoreId) in connections)
        {
            var dbVerdict = databaseReadFailed ? CredentialAuthorityVerdict.Unverified
                : database?.GetValueOrDefault(connectionId, CredentialAuthorityVerdict.Unverified) ?? CredentialAuthorityVerdict.Unverified;
            var sessionVerdict = SessionVerdict(credential, sessionStoreId, sessionReadFailed, sessions);
            if (Revalidate(connectionId, credential, dbVerdict, sessionVerdict, now) is not { } unverifiedAge) continue;
            unverifiedAborts++;
            if (unverifiedAge > oldestUnverifiedAge) oldestUnverifiedAge = unverifiedAge;
        }

        if (unverifiedAborts != 0)
            logger.LogWarning("Aborted {Count} hub connection(s) after an unverified credential grace period; oldest age was {Duration}.", unverifiedAborts, oldestUnverifiedAge);
    }

    private async Task<(SessionReadResult? Sessions, bool Failed)> ReadSessionsAsync(
        IReadOnlyList<(string ConnectionId, HubCredential Credential, string? SessionStoreId)> connections, CancellationToken cancellationToken)
    {
        SessionReadResult? sessions = null;
        var sessionReadFailed = false;
        var sessionCredentials = connections.Where(x => x.Credential.Kind == HubCredentialKind.Session)
            .Select(x => x.SessionStoreId).Where(id => id is not null).Select(id => id!).Distinct(StringComparer.Ordinal).ToArray();

        if (sessionCredentials.Length != 0)
        {
            try { sessions = await source.ReadSessionsAsync(sessionCredentials, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                sessionReadFailed = true;
                logger.LogWarning("Session authority read failed during hub credential revalidation ({ExceptionType}).", exception.GetType().Name);
            }
        }
        if (sessions?.UnreadableSessionIds.Count > 0)
            logger.LogWarning("{Count} session record(s) were unreadable during hub credential revalidation.", sessions.UnreadableSessionIds.Count);
        return (sessions, sessionReadFailed);
    }

    private async Task<(IReadOnlyDictionary<string, CredentialAuthorityVerdict>? Database, bool Failed)> ReadDatabaseAsync(
        IReadOnlyList<(string ConnectionId, HubCredential Credential, string? SessionStoreId)> connections, CancellationToken cancellationToken)
    {
        try { return (await source.ReadDatabaseAsync(connections.Select(x => (x.ConnectionId, x.Credential)).ToArray(), cancellationToken), false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            logger.LogWarning("Database authority read failed during hub credential revalidation ({ExceptionType}).", exception.GetType().Name);
            return (null, true);
        }
    }

    private static CredentialAuthorityVerdict SessionVerdict(HubCredential credential, string? sessionStoreId, bool sessionReadFailed, SessionReadResult? sessions)
    {
        if (credential.Kind == HubCredentialKind.PersonalAccessToken) return CredentialAuthorityVerdict.Valid;
        if (sessionReadFailed || sessionStoreId is null) return CredentialAuthorityVerdict.Unverified;
        if (sessions!.UnreadableSessionIds.Contains(sessionStoreId)) return CredentialAuthorityVerdict.Unverified;
        return sessions.Sessions.TryGetValue(sessionStoreId, out var session) && session.UserId == credential.UserId
            ? CredentialAuthorityVerdict.Valid : CredentialAuthorityVerdict.Revoked;
    }

    private static bool IsRevoked(HubCredential credential, CredentialAuthorityVerdict dbVerdict, CredentialAuthorityVerdict sessionVerdict) =>
        credential.Kind == HubCredentialKind.PersonalAccessToken && dbVerdict == CredentialAuthorityVerdict.Revoked
        || credential.Kind == HubCredentialKind.Session
           && (sessionVerdict == CredentialAuthorityVerdict.Revoked || dbVerdict == CredentialAuthorityVerdict.Revoked);

    private TimeSpan? Revalidate(string connectionId, HubCredential credential, CredentialAuthorityVerdict dbVerdict,
        CredentialAuthorityVerdict sessionVerdict, DateTimeOffset now)
    {
        if (IsRevoked(credential, dbVerdict, sessionVerdict))
        {
            registry.AbortConnection(connectionId);
            return null;
        }

        var authoritativeVerdict = credential.Kind == HubCredentialKind.Session ? sessionVerdict : dbVerdict;
        if (authoritativeVerdict == CredentialAuthorityVerdict.Valid)
        {
            registry.MarkVerified(connectionId, now);
            return null;
        }

        var lastVerified = registry.LastVerifiedAt(connectionId) ?? now;
        var unverifiedAge = now - lastVerified;
        if (unverifiedAge < TimeSpan.FromTicks(options.Value.Interval.Ticks * 2)) return null;
        registry.AbortConnection(connectionId);
        return unverifiedAge;
    }
}
