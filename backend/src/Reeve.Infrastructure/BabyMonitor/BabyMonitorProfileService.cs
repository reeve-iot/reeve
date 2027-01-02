using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Application;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.BabyMonitor;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed class BabyMonitorProfileService(
    ReeveDbContext dbContext,
    IAuthorizationService authorizationService,
    ICurrentUserAccessor currentUserAccessor,
    ISystemClock systemClock,
    IObjectFindings objectFindings,
    IDeviceModelFindingQuery modelFindingQuery,
    IOptions<BabyMonitorOptions> options,
    IBackendCluster cluster,
    ILogger<BabyMonitorProfileService> logger) : IBabyMonitorProfileService
{
    private static readonly TimeSpan SoundClassHistory = TimeSpan.FromDays(30);
    private const int MaxObservedSoundClasses = 50;
    private const string ReferenceObjectType = BabyMonitorProfileReferenceSource.ReferenceObjectType;

    public async Task<IReadOnlyCollection<BabyMonitorProfileResponse>> ListAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await EnsureManagerAsync(actorUserId, cancellationToken);
        var profiles = await dbContext.BabyMonitorProfiles.AsNoTracking()
            .Include(profile => profile.Members)
            .OrderBy(profile => profile.Name)
            .ToListAsync(cancellationToken);
        return await ToResponsesAsync(actorUserId, profiles, cancellationToken);
    }

    public async Task<BabyMonitorProfileResponse> GetAsync(Guid actorUserId, Guid profileId, CancellationToken cancellationToken = default)
    {
        await EnsureManagerAsync(actorUserId, cancellationToken);
        var profile = await dbContext.BabyMonitorProfiles.AsNoTracking()
            .Include(entity => entity.Members)
            .SingleOrDefaultAsync(entity => entity.Id == profileId, cancellationToken)
            ?? throw new BabyMonitorProfileNotFoundException(profileId);
        return (await ToResponsesAsync(actorUserId, [profile], cancellationToken)).Single();
    }

    public async Task<BabyMonitorProfileResponse> CreateAsync(Guid actorUserId, BabyMonitorProfileRequest request, CancellationToken cancellationToken = default)
    {
        await EnsureManagerAsync(actorUserId, cancellationToken);
        await EnsureViewableCameraAsync(actorUserId, request.CameraDeviceId, cancellationToken);
        var memberIds = await ResolveMembersAsync(request.MemberUserIds, [], cancellationToken);

        var now = systemClock.UtcNow;
        var profile = new BabyMonitorProfile(Guid.NewGuid(), actorUserId, now);
        profile.Configure(ToSettings(request), now);
        profile.SetMembers(memberIds);
        dbContext.BabyMonitorProfiles.Add(profile);
        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "babymonitor.profile.created", $"Baby monitor profile '{profile.Name}' created.",
            new { profile.Id, profile.Name, profile.CameraDeviceId, MemberUserIds = memberIds }));
        await SettleWriteAsync(profile.Id, () => SaveAsync(profile.Name, cancellationToken), cancellationToken);
        await TellRoomAsync(profile.Id);

        return await GetAsync(actorUserId, profile.Id, cancellationToken);
    }

    public async Task<BabyMonitorProfileResponse> UpdateAsync(Guid actorUserId, Guid profileId, BabyMonitorProfileRequest request, CancellationToken cancellationToken = default)
    {
        await EnsureManagerAsync(actorUserId, cancellationToken);
        var profile = await dbContext.BabyMonitorProfiles
            .Include(entity => entity.Members)
            .SingleOrDefaultAsync(entity => entity.Id == profileId, cancellationToken)
            ?? throw new BabyMonitorProfileNotFoundException(profileId);
        await EnsureViewableCameraAsync(actorUserId, request.CameraDeviceId, cancellationToken);
        var currentMemberIds = profile.Members.Select(member => member.UserId).ToList();
        var memberIds = await ResolveMembersAsync(request.MemberUserIds, currentMemberIds, cancellationToken);

        if (request.ExpectedVersion is { } expectedVersion)
        {
            dbContext.Entry(profile).Property(p => p.Version).OriginalValue = expectedVersion;
        }

        var previousCamera = profile.CameraDeviceId;
        profile.Configure(ToSettings(request), systemClock.UtcNow);
        var change = profile.SetMembers(memberIds);
        if (!dbContext.ChangeTracker.HasChanges())
        {
            return await GetAsync(actorUserId, profile.Id, cancellationToken);
        }

        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "babymonitor.profile.updated", $"Baby monitor profile '{profile.Name}' updated.",
            new
            {
                profile.Id,
                CameraChanged = previousCamera != profile.CameraDeviceId,
                AddedUserIds = change.Added.Select(member => member.UserId),
                RemovedUserIds = change.Removed.Select(member => member.UserId),
            }));
        await SettleWriteAsync(profile.Id, () => SaveAsync(profile.Name, cancellationToken), cancellationToken);
        await TellRoomAsync(profile.Id);

        return await GetAsync(actorUserId, profile.Id, cancellationToken);
    }

    public async Task DeleteAsync(Guid actorUserId, Guid profileId, CancellationToken cancellationToken = default)
    {
        await EnsureManagerAsync(actorUserId, cancellationToken);
        var profile = await dbContext.BabyMonitorProfiles
            .SingleOrDefaultAsync(entity => entity.Id == profileId, cancellationToken)
            ?? throw new BabyMonitorProfileNotFoundException(profileId);
        dbContext.BabyMonitorProfiles.Remove(profile);
        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "babymonitor.profile.deleted", $"Baby monitor profile '{profile.Name}' deleted.",
            new { profile.Id, profile.Name }));
        await SettleWriteAsync(profile.Id, () => dbContext.SaveChangesAsync(cancellationToken), cancellationToken);
        await TellRoomAsync(profile.Id);
    }

    private async Task SettleWriteAsync(Guid profileId, Func<Task> save, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await objectFindings.LockAsync(cancellationToken);
        await save();
        var references = await new BabyMonitorProfileReferenceSource(dbContext).ReadForObjectsAsync([profileId], cancellationToken);
        await objectFindings.SettleAsync([new FindingObject(ReferenceObjectType, profileId)], references, systemClock.UtcNow, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyCollection<BabyMonitorCandidateResponse>> GetCandidatesAsync(Guid actorUserId, Guid cameraDeviceId, CancellationToken cancellationToken = default)
    {
        await EnsureManagerAsync(actorUserId, cancellationToken);
        await EnsureViewableCameraAsync(actorUserId, cameraDeviceId, cancellationToken);
        var users = await dbContext.Users.AsNoTracking()
            .Where(user => user.Status == UserStatus.Active)
            .OrderBy(user => user.DisplayName)
            .Select(user => new { user.Id, user.DisplayName })
            .ToListAsync(cancellationToken);
        var userIds = users.Select(user => user.Id).ToList();

        var accessByUser = await authorizationService.GetPermanentDeviceAccessByUserAsync(userIds, cameraDeviceId, cancellationToken);

        var result = new List<BabyMonitorCandidateResponse>(users.Count);
        foreach (var user in users)
        {
            var access = accessByUser[user.Id];
            var cameraAccess = !access.CanView ? BabyMonitorCameraAccess.None
                : access.IsTimeRestricted ? BabyMonitorCameraAccess.TimeLimited
                : BabyMonitorCameraAccess.Full;
            result.Add(new BabyMonitorCandidateResponse(user.Id, user.DisplayName, cameraAccess));
        }

        return result;
    }

    public async Task<IReadOnlyCollection<string>> GetObservedSoundClassesAsync(Guid actorUserId, Guid cameraDeviceId, CancellationToken cancellationToken = default)
    {
        await EnsureManagerAsync(actorUserId, cancellationToken);
        await EnsureViewableCameraAsync(actorUserId, cameraDeviceId, cancellationToken);
        var since = systemClock.UtcNow - SoundClassHistory;
        return await dbContext.DeviceEventLogs.AsNoTracking()
            .Where(entry => entry.LogicalDeviceId == cameraDeviceId
                && entry.EventType == DeviceEventTypeTokens.CameraSoundDetected
                && entry.SoundClass != null
                && entry.OccurredAtUtc >= since)
            .Select(entry => entry.SoundClass!)
            .Distinct()
            .OrderBy(soundClass => soundClass)
            .Take(MaxObservedSoundClasses)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyCollection<BabyMonitorLiveSessionResponse>> ListLiveSessionsAsync(Guid actorUserId, Guid profileId, CancellationToken cancellationToken = default)
    {
        await EnsureManagerAsync(actorUserId, cancellationToken);
        var exists = await dbContext.BabyMonitorProfiles.AsNoTracking().AnyAsync(profile => profile.Id == profileId, cancellationToken);
        if (!exists)
        {
            throw new BabyMonitorProfileNotFoundException(profileId);
        }

        var live = await ReadLiveAsync(profileId, cancellationToken);
        if (live.Count == 0)
        {
            return [];
        }

        var userIds = live.Select(session => session.UserId).Distinct().ToList();
        var names = await dbContext.Users.AsNoTracking()
            .Where(user => userIds.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, user => user.DisplayName, cancellationToken);
        return ToLiveSessionResponses(live, names);
    }

    private async Task<IReadOnlyList<BabyMonitorSession>> ReadLiveAsync(Guid profileId, CancellationToken cancellationToken)
    {
        try
        {
            return await cluster.Grains.GetGrain<IBabyMonitorProfileGrain>(profileId).GetSessionsAsync().WaitAsync(cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BabyMonitorUnavailableException(exception);
        }
    }

    private async Task TellRoomAsync(Guid profileId)
    {
        try
        {
            await cluster.Grains.GetGrain<IBabyMonitorProfileGrain>(profileId).ProfileChangedAsync();
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The running baby monitor was not told that profile {ProfileId} changed; it takes the change over while it runs, or when a session starts.", profileId);
        }
    }

    internal static IReadOnlyList<BabyMonitorLiveSessionResponse> ToLiveSessionResponses(
        IReadOnlyList<BabyMonitorSession> live, IReadOnlyDictionary<Guid, string> names)
        => live
            .Select(session => new BabyMonitorLiveSessionResponse(
                session.SessionId, session.UserId, names.GetValueOrDefault(session.UserId) ?? "Unknown user", DeviceTag(session.InstallationId)))
            .OrderBy(response => response.UserDisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(response => response.DeviceTag, StringComparer.Ordinal)
            .ToList();

    private static string DeviceTag(string installationId) => installationId.Length <= 4 ? installationId : installationId[^4..];

    private async Task EnsureManagerAsync(Guid actorUserId, CancellationToken cancellationToken)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.BabyMonitorManage, cancellationToken);
        if (!options.Value.Enabled)
        {
            throw new BabyMonitorDisabledException();
        }
    }

    private async Task EnsureViewableCameraAsync(Guid actorUserId, Guid cameraDeviceId, CancellationToken cancellationToken)
    {
        var isCamera = await dbContext.LogicalDevices.AsNoTracking()
            .AnyAsync(device => device.Id == cameraDeviceId && device.DeviceType == DeviceTypes.Camera && device.RetiredAtUtc == null, cancellationToken);
        if (!isCamera)
        {
            throw new BabyMonitorCameraInvalidException();
        }

        var access = await authorizationService.GetEffectiveDeviceAccessAsync(actorUserId, cameraDeviceId, cancellationToken);
        if (!access.CanView)
        {
            throw new BabyMonitorCameraInvalidException();
        }

        var principal = currentUserAccessor.Principal;
        if (principal is not null && !await authorizationService.IsDeviceWithinPatScopeAsync(principal, cameraDeviceId, cancellationToken))
        {
            throw new BabyMonitorCameraInvalidException();
        }
    }

    private async Task<IReadOnlyCollection<Guid>> ResolveMembersAsync(IReadOnlyCollection<Guid>? requested, IReadOnlyCollection<Guid> currentMemberIds, CancellationToken cancellationToken)
    {
        var wanted = (requested ?? []).Distinct().ToList();
        if (wanted.Count == 0)
        {
            return wanted;
        }

        var currentIds = currentMemberIds.ToHashSet();
        var adding = wanted.Where(id => !currentIds.Contains(id)).ToList();
        if (adding.Count == 0)
        {
            return wanted;
        }

        var active = await dbContext.Users.AsNoTracking()
            .Where(user => adding.Contains(user.Id) && user.Status == UserStatus.Active)
            .Select(user => user.Id)
            .ToListAsync(cancellationToken);
        return active.Count == adding.Count
            ? wanted
            : throw new ArgumentException("Every new member must be an active user.");
    }

    private static BabyMonitorProfileSettings ToSettings(BabyMonitorProfileRequest request)
    {
        var sensitivity = request.SoundSensitivity switch
        {
            BabyMonitorSoundSensitivities.Low => BabyMonitorSoundSensitivity.Low,
            BabyMonitorSoundSensitivities.Medium => BabyMonitorSoundSensitivity.Medium,
            BabyMonitorSoundSensitivities.High => BabyMonitorSoundSensitivity.High,
            _ => throw new ArgumentException("Sound sensitivity must be low, medium or high."),
        };

        return new BabyMonitorProfileSettings(
            request.Name,
            request.CameraDeviceId,
            request.SoundClasses ?? [],
            sensitivity,
            request.SoundOverride is { } o ? new BabyMonitorSoundOverrideSettings(o.Count, o.WindowSeconds, o.MinConfidence) : null,
            request.MotionEnabled,
            request.MotionMinSeconds,
            request.QuietMinutes,
            request.ReminderMinutes);
    }

    private async Task<IReadOnlyCollection<BabyMonitorProfileResponse>> ToResponsesAsync(
        Guid actorUserId, IReadOnlyCollection<BabyMonitorProfile> profiles, CancellationToken cancellationToken)
    {
        var cameraIds = profiles.Where(p => p.CameraDeviceId is not null).Select(p => p.CameraDeviceId!.Value).Distinct().ToList();
        var accessible = await authorizationService.GetAccessibleDevicesFilterAsync(actorUserId, cancellationToken);
        var cameraNames = await dbContext.LogicalDevices.AsNoTracking()
            .Where(accessible)
            .Where(device => cameraIds.Contains(device.Id))
            .ToDictionaryAsync(device => device.Id, device => device.FriendlyName, cancellationToken);

        var principal = currentUserAccessor.Principal;
        if (principal is not null)
        {
            var withinScope = await authorizationService.FilterDevicesWithinPatScopeAsync(principal, cameraNames.Keys.ToList(), cancellationToken);
            foreach (var outOfScope in cameraNames.Keys.Where(id => !withinScope.Contains(id)).ToList())
            {
                cameraNames.Remove(outOfScope);
            }
        }

        var userIds = profiles.SelectMany(p => p.Members).Select(m => m.UserId).Distinct().ToList();
        var userNames = await dbContext.Users.AsNoTracking()
            .Where(user => userIds.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, user => user.DisplayName, cancellationToken);

        bool CameraVisible(BabyMonitorProfile profile) => profile.CameraDeviceId is { } id && cameraNames.ContainsKey(id);
        var findingCounts = await modelFindingQuery.CountOpenErrorsByObjectAsync(
            ReferenceObjectType, profiles.Where(CameraVisible).Select(p => p.Id).ToList(), cancellationToken);

        return profiles.Select(profile => new BabyMonitorProfileResponse(
            profile.Id,
            profile.Name,
            profile.CameraDeviceId,
            profile.CameraDeviceId is { } cameraId ? cameraNames.GetValueOrDefault(cameraId) : null,
            profile.SoundClasses,
            profile.SoundSensitivity.ToString().ToLowerInvariant(),
            profile.SoundOverrideCount is { } count
                ? new BabyMonitorSoundOverride(count, profile.SoundOverrideWindowSeconds!.Value, profile.SoundOverrideMinConfidence!.Value)
                : null,
            profile.MotionEnabled,
            profile.MotionMinSeconds,
            profile.QuietMinutes,
            profile.ReminderMinutes,
            profile.Members
                .Select(member => new BabyMonitorProfileMemberResponse(member.UserId, userNames.GetValueOrDefault(member.UserId, "")))
                .OrderBy(member => member.DisplayName)
                .ToList(),
            profile.Version,
            profile.UpdatedAtUtc)
        {
            ModelFindingCount = CameraVisible(profile) ? findingCounts.GetValueOrDefault(profile.Id) : 0,
        }).ToList();
    }

    private async Task SaveAsync(string name, CancellationToken cancellationToken)
    {
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: "23505", ConstraintName: "IX_baby_monitor_profiles_Name" })
        {
            throw new DuplicateResourceException($"A baby monitor profile named '{name}' already exists.");
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: "23505" or "23503" })
        {
            throw new BabyMonitorProfileConflictException();
        }
    }

    private AuditEntry CreateAudit(Guid actorUserId, string eventType, string description, object metadata)
        => new(Guid.NewGuid(), actorUserId, eventType, "babymonitor", description, JsonSerializer.Serialize(metadata), systemClock.UtcNow);
}
