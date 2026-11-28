using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.BabyMonitor;
using Reeve.Cluster;
using Reeve.Cluster.Redis;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using StackExchange.Redis;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed class BabyMonitorSessionService(ReeveDbContext db, IAuthorizationService authorization,
    DeviceAccessContextProvider accessContexts, ISystemClock clock, IBabyMonitorUseAccess useAccess,
    IBabyMonitorSessionStore sessions, BabyMonitorStateReader stateReader, IBabyMonitorStream stream,
    IBabyMonitorStateStore states, IRedisClaims claims, IOptions<BabyMonitorOptions> options,
    ILogger<BabyMonitorSessionService> logger) : IBabyMonitorSessionService
{
    private static readonly TimeSpan HeartbeatAccessCheckBudget = TimeSpan.FromSeconds(2);

    public async Task<IReadOnlyCollection<BabyMonitorMyProfileResponse>> ListMineAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        if (!await db.Users.AnyAsync(user => user.Id == userId && user.Status == UserStatus.Active, cancellationToken)) return [];
        var profiles = await db.BabyMonitorProfiles.AsNoTracking().Where(profile => profile.Members.Any(member => member.UserId == userId) && profile.CameraDeviceId != null).OrderBy(profile => profile.Name).ToListAsync(cancellationToken);
        if (profiles.Count == 0) return [];
        var cameraIds = profiles.Select(profile => profile.CameraDeviceId!.Value).Distinct().ToArray();
        var accessible = await authorization.GetAccessibleDevicesFilterAsync(userId, cancellationToken);
        var cameras = await db.LogicalDevices.AsNoTracking().Where(accessible).Where(device => cameraIds.Contains(device.Id) && device.RetiredAtUtc == null)
            .ToDictionaryAsync(device => device.Id, device => device.FriendlyName, cancellationToken);
        var context = await accessContexts.GetAsync(userId, cancellationToken);
        return profiles.Where(profile => cameras.ContainsKey(profile.CameraDeviceId!.Value)).Select(profile =>
        {
            var access = DeviceAccessContextProvider.ResolveAccess(context, profile.CameraDeviceId!.Value, clock.UtcNow);
            return new BabyMonitorMyProfileResponse(profile.Id, profile.Name, profile.CameraDeviceId.Value,
                cameras[profile.CameraDeviceId.Value], access.CanControl, access.IsTimeRestricted);
        }).ToArray();
    }

    public async Task<BabyMonitorSessionResponse> StartAsync(Guid userId, Guid profileId, BabyMonitorStartSessionRequest request, CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        if ((await useAccess.CheckAsync(userId, profileId, cancellationToken)).Verdict != BabyMonitorUseVerdict.Allowed) throw new BabyMonitorProfileNotFoundException(profileId);
        var id = await RedisAsync(() => sessions.CreateAsync(profileId, userId, request.InstallationId, cancellationToken));
        var state = await RedisAsync(() => stateReader.ReadAsync(profileId, cancellationToken));
        try
        {
            await RedisAsync(() => stream.AppendSessionStartedAsync(profileId, id, userId, cancellationToken));
        }
        catch (BabyMonitorUnavailableException exception)
        {
            logger.LogWarning(exception, "Baby monitor could not record the start of session {SessionId} on profile {ProfileId}.", id, profileId);
        }
        return new(id, options.Value.HeartbeatIntervalSeconds, options.Value.SessionTtlSeconds, state);
    }

    public async Task<BabyMonitorStateResponse> HeartbeatAsync(Guid userId, Guid profileId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        var record = await RedisAsync(() => sessions.GetAsync(profileId, sessionId, cancellationToken));
        if (record is null || record.UserId != userId) throw new BabyMonitorSessionUnknownException();
        if (await TryCheckUseAsync(userId, profileId, sessionId, cancellationToken) is { } verdict && verdict != BabyMonitorUseVerdict.Allowed)
        {
            await RedisAsync(() => sessions.DeleteAsync(profileId, sessionId, cancellationToken));
            throw new BabyMonitorAccessRevokedException();
        }
        if (!await RedisAsync(() => sessions.TryRenewAsync(profileId, sessionId, cancellationToken))) throw new BabyMonitorSessionUnknownException();
        return await RedisAsync(() => stateReader.ReadAsync(profileId, cancellationToken));
    }

    private async Task<BabyMonitorUseVerdict?> TryCheckUseAsync(Guid userId, Guid profileId, Guid sessionId, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(HeartbeatAccessCheckBudget);
        try
        {
            return (await useAccess.CheckAsync(userId, profileId, budget.Token).WaitAsync(budget.Token)).Verdict;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Baby monitor could not check access for session {SessionId} on profile {ProfileId}; its lease is renewed anyway.", sessionId, profileId);
            return null;
        }
    }

    public async Task EndAsync(Guid userId, Guid profileId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        var record = await RedisAsync(() => sessions.GetAsync(profileId, sessionId, cancellationToken));
        if (record is null) return;
        if (record.UserId != userId) throw new BabyMonitorSessionUnknownException();
        await RedisAsync(() => sessions.DeleteAsync(profileId, sessionId, cancellationToken));
    }

    public async Task<BabyMonitorStateResponse> GetStateAsync(Guid userId, Guid profileId, CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        if ((await useAccess.CheckAsync(userId, profileId, cancellationToken)).Verdict != BabyMonitorUseVerdict.Allowed) throw new BabyMonitorProfileNotFoundException(profileId);
        return await RedisAsync(() => stateReader.ReadAsync(profileId, cancellationToken));
    }

    public async Task AcknowledgeAsync(Guid userId, Guid profileId, Guid episodeId, CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        if ((await useAccess.CheckAsync(userId, profileId, cancellationToken)).Verdict != BabyMonitorUseVerdict.Allowed) throw new BabyMonitorProfileNotFoundException(profileId);
        var stateRead = await RedisAsync(() => states.ReadAsync(profileId, cancellationToken));
        var currentEpisodeId = stateRead.State?.Machine.Episode?.Id;
        if (currentEpisodeId is null || currentEpisodeId != episodeId) throw new BabyMonitorEpisodeNotCurrentException(episodeId);
        if (stateRead.State?.Machine.Episode?.AcknowledgedAt is not null) return;
        await RedisAsync(() => stream.AppendAcknowledgeAsync(profileId, episodeId, userId, cancellationToken));
    }

    public async Task RequestTestAlertAsync(Guid userId, Guid profileId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        var record = await RedisAsync(() => sessions.GetAsync(profileId, sessionId, cancellationToken));
        if (record is null || record.UserId != userId) throw new BabyMonitorSessionUnknownException();
        if ((await useAccess.CheckAsync(userId, profileId, cancellationToken)).Verdict != BabyMonitorUseVerdict.Allowed)
        {
            await RedisAsync(() => sessions.DeleteAsync(profileId, sessionId, cancellationToken));
            throw new BabyMonitorAccessRevokedException();
        }
        var cooldown = TimeSpan.FromSeconds(options.Value.TestAlertCooldownSeconds);
        var key = TestAlertClaimKey(profileId, sessionId);
        var claim = await RedisAsync(() => claims.ClaimAsync(key, cooldown, CancellationToken.None));
        if (claim is ClaimResult.Lost) throw new BabyMonitorTestAlertRateLimitedException();
        if (claim is not ClaimResult.Won won) throw new BabyMonitorUnavailableException(new InvalidOperationException($"The test alert cooldown was not decided: {claim.GetType().Name}."));
        try
        {
            await RedisAsync(() => stream.AppendTestAsync(profileId, sessionId, userId, cancellationToken));
        }
        catch (BabyMonitorUnavailableException)
        {
            await ReleaseCooldownAsync(key, won.Token);
            throw;
        }
    }

    private static readonly TimeSpan ReleaseTimeout = TimeSpan.FromSeconds(1);

    private static string TestAlertClaimKey(Guid profileId, Guid sessionId) => $"babymonitor-test:{profileId:N}:{sessionId:N}";

    private async Task ReleaseCooldownAsync(string key, Guid token)
    {
        using var timeout = new CancellationTokenSource(ReleaseTimeout);
        try { await claims.ReleaseAsync(key, token, timeout.Token); }
        catch (Exception exception) when (exception is RedisException or CommitOutcomeUnknownException or OperationCanceledException)
        {
            logger.LogWarning(exception, "Baby monitor could not release the test alert cooldown {Key}; it expires on its own.", key);
        }
    }

    private void EnsureEnabled()
    {
        if (!options.Value.Enabled) throw new BabyMonitorDisabledException();
    }

    private static async Task<T> RedisAsync<T>(Func<Task<T>> operation)
    {
        try { return await operation(); }
        catch (Exception exception) when (exception is RedisException or RedisTimeoutException) { throw new BabyMonitorUnavailableException(exception); }
    }

    private static async Task RedisAsync(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception exception) when (exception is RedisException or RedisTimeoutException) { throw new BabyMonitorUnavailableException(exception); }
    }
}
