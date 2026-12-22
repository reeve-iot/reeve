using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.BabyMonitor;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed class BabyMonitorSessionService(ReeveDbContext db, IAuthorizationService authorization,
    DeviceAccessContextProvider accessContexts, ISystemClock clock, IBabyMonitorUseAccess useAccess,
    IBackendCluster cluster, IOptions<BabyMonitorOptions> options,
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
        await EnsureUsableAsync(userId, profileId, cancellationToken);
        var start = await AskAsync(profileId, room => room.StartSessionAsync(userId, request.InstallationId), cancellationToken);
        return start switch
        {
            { Outcome: BabyMonitorSessionStartOutcome.LimitReached } => throw new BabyMonitorSessionLimitException(),
            { State: { } state } => new BabyMonitorSessionResponse(
                start.SessionId, options.Value.HeartbeatIntervalSeconds, options.Value.SessionTtlSeconds, ToResponse(profileId, state)),
            _ => throw new BabyMonitorProfileNotFoundException(profileId),
        };
    }

    public async Task<BabyMonitorStateResponse> HeartbeatAsync(Guid userId, Guid profileId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        if (await TryCheckUseAsync(userId, profileId, sessionId, cancellationToken) is { } verdict && verdict != BabyMonitorUseVerdict.Allowed)
        {
            throw await RefuseAsync(userId, profileId, sessionId, cancellationToken);
        }

        var state = await AskAsync(profileId, room => room.HeartbeatAsync(sessionId, userId), cancellationToken)
            ?? throw new BabyMonitorSessionUnknownException();
        return ToResponse(profileId, state);
    }

    public async Task EndAsync(Guid userId, Guid profileId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        if (await AskAsync(profileId, room => room.EndSessionAsync(sessionId, userId), cancellationToken) == BabyMonitorSessionEnd.NotYours)
        {
            throw new BabyMonitorSessionUnknownException();
        }
    }

    public async Task<BabyMonitorStateResponse> GetStateAsync(Guid userId, Guid profileId, CancellationToken cancellationToken = default)
    {
        await EnsureUsableAsync(userId, profileId, cancellationToken);
        return ToResponse(profileId, await AskAsync(profileId, room => room.GetStateAsync(), cancellationToken));
    }

    public async Task AcknowledgeAsync(Guid userId, Guid profileId, Guid episodeId, CancellationToken cancellationToken = default)
    {
        await EnsureUsableAsync(userId, profileId, cancellationToken);
        if (!await AskAsync(profileId, room => room.AcknowledgeAsync(episodeId, userId), cancellationToken))
        {
            throw new BabyMonitorEpisodeNotCurrentException(episodeId);
        }
    }

    public async Task RequestTestAlertAsync(Guid userId, Guid profileId, Guid sessionId, CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        if ((await useAccess.CheckAsync(userId, profileId, cancellationToken)).Verdict != BabyMonitorUseVerdict.Allowed)
        {
            throw await RefuseAsync(userId, profileId, sessionId, cancellationToken);
        }

        switch (await AskAsync(profileId, room => room.TestAlertAsync(sessionId, userId), cancellationToken))
        {
            case BabyMonitorTestAlert.SessionUnknown: throw new BabyMonitorSessionUnknownException();
            case BabyMonitorTestAlert.TooSoon: throw new BabyMonitorTestAlertRateLimitedException();
        }
    }

    internal static BabyMonitorStateResponse ToResponse(Guid profileId, BabyMonitorRoomView view)
    {
        string? NameOf(Guid? userId) => userId is { } id ? view.MemberNames.GetValueOrDefault(id) : null;

        var episode = view.Episode is { } open
            ? new BabyMonitorEpisodeResponse(
                open.Id, open.StartedAt, open.FromSound ? BabyMonitorTriggers.Sound : BabyMonitorTriggers.Motion, open.SoundClass,
                open.LastActivityAt, open.RingCount, open.AcknowledgedAt is not null, open.AcknowledgedBy, NameOf(open.AcknowledgedBy))
            : null;
        var events = view.Recent
            .Select(item => new BabyMonitorRecentEventResponse(
                item.At, item.Kind, item.Trigger, item.SoundClass, item.UserId, NameOf(item.UserId), item.Reason))
            .ToArray();
        return new BabyMonitorStateResponse(profileId, view.At, view.EvaluatedAt, episode, view.Health, events)
        {
            EvaluatorLastCommittedAtUtc = view.EvaluatedAt,
        };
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

    private async Task<Exception> RefuseAsync(Guid userId, Guid profileId, Guid sessionId, CancellationToken cancellationToken) =>
        await AskAsync(profileId, room => room.EndSessionAsync(sessionId, userId), cancellationToken) == BabyMonitorSessionEnd.Ended
            ? new BabyMonitorAccessRevokedException()
            : new BabyMonitorSessionUnknownException();

    private async Task EnsureUsableAsync(Guid userId, Guid profileId, CancellationToken cancellationToken)
    {
        EnsureEnabled();
        if ((await useAccess.CheckAsync(userId, profileId, cancellationToken)).Verdict != BabyMonitorUseVerdict.Allowed)
        {
            throw new BabyMonitorProfileNotFoundException(profileId);
        }
    }

    private void EnsureEnabled()
    {
        if (!options.Value.Enabled) throw new BabyMonitorDisabledException();
    }

    private async Task<T> AskAsync<T>(Guid profileId, Func<IBabyMonitorProfileGrain, Task<T>> ask, CancellationToken cancellationToken)
    {
        try
        {
            return await ask(cluster.Grains.GetGrain<IBabyMonitorProfileGrain>(profileId)).WaitAsync(cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BabyMonitorUnavailableException(exception);
        }
    }
}
