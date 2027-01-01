using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Workloads.Abstractions;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginAutoUpdateProcessor(
    ReeveDbContext db,
    IAuditWriter auditWriter,
    ISystemClock clock,
    ILogger<PluginRepositoryService> logger,
    IActivePluginUpdates activeUpdates,
    Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime,
    PluginsOptions options,
    PluginReleaseInstaller installer,
    PluginUpdateSnapshots snapshots,
    PluginWorkloadUpdateStager stager,
    IWorkloadInstanceRepository workloadInstances)
{
    private const string AutoUpdateSubscriptionEntityType = "PluginAutoUpdateSubscription";

    private const string AutoUpdateBlockedAction = "plugin.autoupdate.blocked";

    public async Task ProcessAutoUpdateSubscriptionsAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        var subscriptions = await db.PluginAutoUpdateSubscriptions
            .Where(s => s.RepositoryId == repositoryId && s.Mode != PluginAutoUpdateMode.None)
            .ToListAsync(cancellationToken);
        if (subscriptions.Count == 0) return;

        var releases = await db.PluginRepositoryReleases
            .AsNoTracking()
            .Where(r => r.RepositoryId == repositoryId && !r.IsYanked)
            .ToListAsync(cancellationToken);
        if (releases.Count == 0) return;

        var pass = new AutoUpdatePass(
            repositoryId,
            releases,
            await db.PluginInstallations.AsNoTracking()
                .ToDictionaryAsync(installation => installation.PluginTypeId, StringComparer.Ordinal, cancellationToken),
            new AutoUpdateRolloutLedger(auditWriter, logger, clock, options.AutoUpdateMaxAttempts));

        foreach (var sub in subscriptions)
        {
            await ProcessAndSaveAsync(pass, sub, cancellationToken);
        }
    }

    private async Task ProcessAndSaveAsync(
        AutoUpdatePass pass, PluginAutoUpdateSubscription sub, CancellationToken cancellationToken)
    {
        try
        {
            await ProcessSubscriptionAsync(pass, sub, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            logger.LogWarning(ex,
                "Plugin auto-update: subscription {SubId} was changed while the pass looked at it; it is looked at again next pass.", sub.Id);
            db.Entry(sub).State = EntityState.Detached;
        }
    }

    private async Task ProcessSubscriptionAsync(
        AutoUpdatePass pass, PluginAutoUpdateSubscription sub, CancellationToken cancellationToken)
    {
        var running = await db.PluginOperations.AsNoTracking().SingleOrDefaultAsync(
            operation => operation.PluginTypeId == sub.PluginTypeId && operation.FinishedUtc == null, cancellationToken);
        await db.Entry(sub).ReloadAsync(cancellationToken);
        if (db.Entry(sub).State == EntityState.Detached) return;

        sub.RecordCheck(clock.UtcNow);

        var baseline = AutoUpdateMatcher.Higher(
            sub.BaselineVersion,
            pass.Installations.GetValueOrDefault(sub.PluginTypeId)?.InstalledVersion);
        var pick = AutoUpdateHostGate.Pick(sub.Mode, baseline, pass.Releases, sub.PluginTypeId, hostRuntime);

        if (running is not null)
        {
            await WaitForOperationAsync(pass, sub, running, pick.Candidate, cancellationToken);
            return;
        }

        await ClearSupersededParkAsync(sub, baseline, cancellationToken);
        await ReconcileHostHoldAsync(sub, pick, cancellationToken);

        var candidate = pick.Candidate;
        if (candidate == null) return;

        if (!await pass.Rollouts.AdmitCandidateAsync(sub, candidate, cancellationToken)) return;

        await ApplyCandidateAsync(pass, sub, candidate, cancellationToken);
    }

    private async Task WaitForOperationAsync(
        AutoUpdatePass pass, PluginAutoUpdateSubscription sub, PluginOperation running, string? candidate,
        CancellationToken cancellationToken)
    {
        var waiting = running.IsSubscriptionAttempt ? running.ToVersion : candidate;
        if (waiting is null) return;

        if (await activeUpdates.ForTypeAsync(sub.PluginTypeId, cancellationToken) is { } rolling
            && !rolling.IsProgressing(clock.UtcNow, activeUpdates.PhaseBudget)
            && (running.IsSubscriptionAttempt || !string.Equals(rolling.ToVersion, waiting, StringComparison.Ordinal)))
        {
            await pass.Rollouts.ReportStalledAsync(sub, waiting, rolling, cancellationToken);
            return;
        }

        LogPluginAutoUpdateSubscriptionWaiting(logger, sub.Id, waiting, new PluginOperationRunningException(running).Message);
    }

    private async Task ClearSupersededParkAsync(
        PluginAutoUpdateSubscription sub, string baseline, CancellationToken cancellationToken)
    {
        if (sub.PendingApprovalVersion is not { } supersededPark
            || AutoUpdateMatcher.Permits(sub.Mode, baseline, supersededPark))
            return;

        sub.ClearPendingApproval();
        await auditWriter.WriteAsync(new AuditEntry(null, "plugin.autoupdate.park_superseded",
            AutoUpdateSubscriptionEntityType, sub.Id,
            new { sub.PluginTypeId, parkedVersion = supersededPark, baselineVersion = baseline }),
            cancellationToken);
    }

    private async Task ApplyCandidateAsync(
        AutoUpdatePass pass, PluginAutoUpdateSubscription sub, string candidate, CancellationToken cancellationToken)
    {
        var release = pass.ReleasesByVersion[candidate];
        var carried = UnsavedWork.Mark(db);
        try
        {
            await AttemptCandidateAsync(pass, sub, candidate, release, cancellationToken);
        }
        catch (PluginInstallFailedException ex) when (IsWait(ex.Reason) && !cancellationToken.IsCancellationRequested)
        {
            LogPluginAutoUpdateSubscriptionWaiting(logger, sub.Id, candidate, ex.Message);
            carried.DiscardSince(db);
        }
        catch (PluginInstallFailedException ex) when (ex.Reason == PluginRepositoryService.WorkloadUpdateRefusedReason && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Plugin auto-update: subscription {SubId} parked {Version}: the workload update was refused.", sub.Id, candidate);
            carried.DiscardSince(db);
            await ParkRefusedWorkloadUpdateAsync(sub, candidate, ex, cancellationToken);
        }
        catch (PluginInstallRequiresConfirmationException ex) when (!cancellationToken.IsCancellationRequested)
        {
            carried.DiscardSince(db);
            await ParkReportedAsync(
                sub, candidate, ex.Anomalies.Select(a => new PluginUpdateAnomaly(a.Code, a.Severity, a.Previous, a.Candidate)).ToList(), cancellationToken);
        }
        catch (PluginInstallFailedException ex) when (
            ex.Reason == PluginInstallFailedException.PoolPythonUnfitReason && !cancellationToken.IsCancellationRequested)
        {
            carried.DiscardSince(db);
            await ParkReportedAsync(sub, candidate, [PythonUnfit(ex.Message)], cancellationToken);
        }
        catch (PluginInstallFailedException ex) when (
            ex.Reason == PluginInstallFailedException.ContainerSourceDiffersReason && !cancellationToken.IsCancellationRequested)
        {
            carried.DiscardSince(db);
            await ParkReportedAsync(
                sub, candidate, [new PluginUpdateAnomaly(ex.Reason, PluginAnomalySeverity.Critical, null, ex.Message)], cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            await ReportApplyFailedAsync(sub, candidate, carried, ex, cancellationToken);
        }
    }

    private static bool IsWait(string reason) =>
        reason is PluginInstallFailedException.InstallInProgressReason or PluginInstallFailedException.InstallPoolNotAnsweringReason;

    private async Task AttemptCandidateAsync(
        AutoUpdatePass pass, PluginAutoUpdateSubscription sub, string candidate, PluginRepositoryRelease release,
        CancellationToken cancellationToken)
    {
        if (await WaitsAsync(pass, sub, candidate, cancellationToken))
            return;

        var parkAnomalies = await DetectParkAnomaliesAsync(pass.RepositoryId, sub, candidate, cancellationToken);
        if (await PythonRefusalAsync(release, cancellationToken) is { } unfit)
            parkAnomalies.Add(PythonUnfit(unfit));
        var (request, requiredMissingForCandidate, grantRead) = await BuildUnattendedRequestAsync(pass, sub, candidate, parkAnomalies, cancellationToken);

        var sameVersion = string.Equals(sub.PendingApprovalVersion, candidate, StringComparison.Ordinal);
        await RecordParkAsync(sub, candidate, sameVersion, parkAnomalies, requiredMissingForCandidate, cancellationToken);

        if (parkAnomalies.Count > 0 || AutoUpdateParkAnomalies.AwaitsOperator(sub, candidate))
            return;

        if (sameVersion && AutoUpdateParkAnomalies.Codes(sub.PendingApprovalAnomaliesJson).Contains(PluginRepositoryService.WorkloadUpdateRefusedReason))
            return;

        if (await stager.ParkedBeforeStagingAsync(sub, release, cancellationToken))
            return;

        var priorVersion = pass.Installations.GetValueOrDefault(sub.PluginTypeId)?.InstalledVersion
            ?? sub.LastAppliedVersion ?? sub.BaselineVersion;
        var installed = await installer.InstallReleaseAsync(
            actorUserId: await SystemAdminUserResolver.ResolveAsync(db, cancellationToken),
            repositoryId: pass.RepositoryId,
            request: request,
            isAutoUpdate: true,
            cancellationToken: cancellationToken,
            grantRead: grantRead);

        await pass.Rollouts.RecordInstallReturnedAsync(sub, candidate, priorVersion, installed, cancellationToken);
    }

    private async Task<bool> WaitsAsync(
        AutoUpdatePass pass, PluginAutoUpdateSubscription sub, string candidate,
        CancellationToken cancellationToken)
    {
        if (await activeUpdates.ForTypeAsync(sub.PluginTypeId, cancellationToken) is not { } rolling
            || string.Equals(rolling.ToVersion, candidate, StringComparison.Ordinal))
            return false;

        if (rolling.IsProgressing(clock.UtcNow, activeUpdates.PhaseBudget))
        {
            LogPluginAutoUpdateSubscriptionWaitingForRollingUpdate(logger, sub.Id, rolling.ToVersion, candidate);
        }
        else
        {
            await pass.Rollouts.ReportStalledAsync(sub, candidate, rolling, cancellationToken);
        }

        return true;
    }

    private async Task<List<PluginUpdateAnomaly>> DetectParkAnomaliesAsync(
        Guid repositoryId, PluginAutoUpdateSubscription sub, string candidate, CancellationToken cancellationToken)
    {
        var parkPrevious  = await snapshots.BuildPreviousSnapshotAsync(sub.PluginTypeId, cancellationToken);
        var parkCandidate = await snapshots.BuildCandidateSnapshotForVersionAsync(
            repositoryId, candidate, cancellationToken,
            parkPrevious?.SignatureStatus == SignatureStatus.Verified ? parkPrevious.VerifyingPublicKeyMlDsa65 : null);
        var parkAnomalies = parkCandidate is null
            ? new List<PluginUpdateAnomaly>()
            : PluginUpdateAnomalyDetector.Detect(parkPrevious, parkCandidate).ToList();
        parkAnomalies.AddRange(await snapshots.SourceChangeAnomaliesAsync(repositoryId, sub.PluginTypeId, cancellationToken));
        return parkAnomalies;
    }

    private async Task<string?> PythonRefusalAsync(PluginRepositoryRelease release, CancellationToken cancellationToken) =>
        (await PluginReleasePython.ReadAsync(db, workloadInstances, [release], logger, cancellationToken)).GetValueOrDefault(release.Id)?.Refusal;

    private static PluginUpdateAnomaly PythonUnfit(string refusal) =>
        new(PluginInstallFailedException.PoolPythonUnfitReason, PluginAnomalySeverity.Critical, null, refusal);

    private async Task<(InstallPluginFromRepositoryRequest Request, IReadOnlyList<string> RequiredMissing, PluginGrantReading GrantRead)> BuildUnattendedRequestAsync(
        AutoUpdatePass pass, PluginAutoUpdateSubscription sub, string candidate, List<PluginUpdateAnomaly> parkAnomalies,
        CancellationToken cancellationToken)
    {
        var repositoryId = pass.RepositoryId;
        var priorGrant = Reeve.Domain.Entities.DeploymentGrantPrecedence.ForSource(
            await db.PluginGrants.AsNoTracking()
                .Where(g => g.RepositoryId == repositoryId).ToListAsync(cancellationToken),
            repositoryId, sub.PluginTypeId);
        var installedReleaseGrant = priorGrant is null
            ? ((IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?)null
            : (priorGrant.GrantedCodes(), priorGrant.GrantedDeviceTypes(), priorGrant.GrantedHosts());
        var installation = pass.Installations.GetValueOrDefault(sub.PluginTypeId);
        var candidatePermissions = await snapshots.RequestedPermissionsForVersionAsync(repositoryId, candidate, cancellationToken);
        var installedPermissions = await AutoUpdateHostChange.InstalledRequestAsync(db, installation, logger, cancellationToken);
        var carriedDeviceTypes = CarriedDeviceTypes(
            installedReleaseGrant?.DeviceTypes ?? [], installedPermissions, candidatePermissions, parkAnomalies);

        var request = new InstallPluginFromRepositoryRequest(
            Version: candidate,
            DisplayName: sub.PluginTypeId,
            IsEnabled: false,
            GrantedPermissions: installedReleaseGrant?.Codes.ToList() ?? new List<string>(),
            GrantedDeviceTypes: carriedDeviceTypes.ToList(),
            GrantedHosts: installedReleaseGrant?.Hosts.ToList() ?? new List<string>(),
            InstanceId: (await PluginInstanceQueries.OldestInstanceAsync(db, sub.PluginTypeId, cancellationToken))?.Id);

        if (candidatePermissions is null)
            return (request, Array.Empty<string>(), PluginGrantReading.Of(priorGrant));

        var requiredMissingForCandidate = PluginReleaseManifest.MissingRequiredCodes(candidatePermissions, PluginReleaseManifest.DeriveEffectiveGrant(
            candidatePermissions, request.GrantedPermissions, request.GrantedDeviceTypes, request.GrantedHosts).Codes);
        if (requiredMissingForCandidate.Count > 0)
            parkAnomalies.Add(new PluginUpdateAnomaly(
                PluginRequiredPermissionsMissingException.RequiredPermissionsMissingReason, PluginAnomalySeverity.Warning,
                null, string.Join(",", requiredMissingForCandidate)));

        if (AutoUpdateHostChange.Judge(
                sub.PluginTypeId, installedPermissions, request.GrantedHosts ?? [],
                candidatePermissions.Hosts, logger) is { } hostsChanged)
            parkAnomalies.Add(hostsChanged);

        return (request, requiredMissingForCandidate, PluginGrantReading.Of(priorGrant));
    }

    private static IReadOnlyCollection<string> CarriedDeviceTypes(
        IReadOnlyCollection<string> carriedDeviceTypes,
        Reeve.PluginAbstractions.PluginManifestPermissions? installedPermissions,
        Reeve.PluginAbstractions.PluginManifestPermissions? candidatePermissions,
        List<PluginUpdateAnomaly> parkAnomalies)
    {
        if (candidatePermissions is null)
            return carriedDeviceTypes;

        if (AutoUpdateApprovedGrant.UnattendedDeviceTypes(carriedDeviceTypes, installedPermissions, candidatePermissions) is { } kept)
            return kept;

        parkAnomalies.Add(AutoUpdateApprovedGrant.DeviceTypesNeedChoice(installedPermissions, candidatePermissions));
        return carriedDeviceTypes;
    }

    private async Task RecordParkAsync(
        PluginAutoUpdateSubscription sub, string candidate, bool sameVersion, List<PluginUpdateAnomaly> parkAnomalies,
        IReadOnlyList<string> requiredMissingForCandidate, CancellationToken cancellationToken)
    {
        var holdJson = sameVersion
            ? AutoUpdateParkAnomalies.Refresh(sub.PendingApprovalAnomaliesJson, parkAnomalies)
            : parkAnomalies.Count > 0 ? AutoUpdateParkAnomalies.Serialize(parkAnomalies) : null;
        if (holdJson is null)
            return;

        sub.SetPendingApproval(candidate, holdJson,
            sameVersion ? sub.PendingApprovalDetectedUtc ?? clock.UtcNow : clock.UtcNow);
        sub.RecordCheck(clock.UtcNow);

        var anomalyCodes = AutoUpdateParkAnomalies.Codes(holdJson);
        object blocked = requiredMissingForCandidate.Count > 0
            ? new
            {
                sub.PluginTypeId,
                newVersion = candidate,
                anomalies = anomalyCodes,
                reason = PluginRequiredPermissionsMissingException.RequiredPermissionsMissingReason,
                missing = requiredMissingForCandidate,
            }
            : new { sub.PluginTypeId, newVersion = candidate, anomalies = anomalyCodes };
        await auditWriter.WriteAsync(new AuditEntry(null, AutoUpdateBlockedAction,
            AutoUpdateSubscriptionEntityType, sub.Id, blocked), cancellationToken);
    }

    private async Task ParkRefusedWorkloadUpdateAsync(
        PluginAutoUpdateSubscription sub, string candidate, PluginInstallFailedException ex, CancellationToken cancellationToken)
    {
        var refusedJson = AutoUpdateParkAnomalies.Serialize(
            [new PluginUpdateAnomaly(PluginRepositoryService.WorkloadUpdateRefusedReason, PluginAnomalySeverity.Critical, null, ex.Message)]);
        sub.SetPendingApproval(candidate, refusedJson, clock.UtcNow);
        await auditWriter.WriteAsync(new AuditEntry(null, AutoUpdateBlockedAction,
            AutoUpdateSubscriptionEntityType, sub.Id,
            new { sub.PluginTypeId, newVersion = candidate, anomalies = new[] { PluginRepositoryService.WorkloadUpdateRefusedReason }, reason = ex.Message }),
            cancellationToken);
    }

    private async Task ParkReportedAsync(
        PluginAutoUpdateSubscription sub, string candidate, IReadOnlyList<PluginUpdateAnomaly> reported,
        CancellationToken cancellationToken)
    {
        var sameVersion = string.Equals(sub.PendingApprovalVersion, candidate, StringComparison.Ordinal);
        var holdJson = sameVersion
            ? AutoUpdateParkAnomalies.Refresh(sub.PendingApprovalAnomaliesJson, reported)
            : AutoUpdateParkAnomalies.Serialize(reported);
        if (logger.IsEnabled(LogLevel.Information))
        {
            var anomalies = string.Join(", ", reported.Select(a => a.Code));
            LogPluginAutoUpdateSubscriptionParked(logger, sub.Id, candidate, anomalies);
        }
        if (holdJson is null)
            return;

        sub.SetPendingApproval(candidate, holdJson,
            sameVersion ? sub.PendingApprovalDetectedUtc ?? clock.UtcNow : clock.UtcNow);
        await auditWriter.WriteAsync(new AuditEntry(null, AutoUpdateBlockedAction,
            AutoUpdateSubscriptionEntityType, sub.Id,
            new { sub.PluginTypeId, newVersion = candidate, anomalies = AutoUpdateParkAnomalies.Codes(holdJson) }),
            cancellationToken);
    }

    private async Task ReportApplyFailedAsync(
        PluginAutoUpdateSubscription sub, string candidate, UnsavedWork carried, Exception ex, CancellationToken cancellationToken)
    {
        var reason = ex switch
        {
            PluginInstallFailedException pife => pife.Reason,
            Reeve.Application.Workloads.WorkloadProviderSwitchPendingException => Reeve.Application.Workloads.WorkloadProviderSwitchPendingException.ErrorCode,
            _ => "auto_update_error",
        };
        logger.LogWarning(ex, "Plugin auto-update: subscription {SubId} apply failed ({Reason}).", sub.Id, reason);
        carried.DiscardSince(db);

        await auditWriter.WriteAsync(new AuditEntry(
            null,
            "plugin.autoupdate.applied",
            AutoUpdateSubscriptionEntityType,
            sub.Id,
            new
            {
                sub.PluginTypeId,
                attemptedVersion = candidate,
                success = false,
                reason,
            }),
            cancellationToken);
    }

    private async Task ReconcileHostHoldAsync(
        PluginAutoUpdateSubscription sub, AutoUpdateHostPick pick, CancellationToken cancellationToken)
    {
        if (AutoUpdateHostGate.IsHostHold(sub)
            && (pick.Candidate is not null || !string.Equals(sub.PendingApprovalVersion, pick.HeldVersion, StringComparison.Ordinal)))
        {
            var released = sub.PendingApprovalVersion;
            sub.ClearPendingApproval();
            await auditWriter.WriteAsync(new AuditEntry(null, "plugin.autoupdate.park_superseded",
                AutoUpdateSubscriptionEntityType, sub.Id,
                new { sub.PluginTypeId, parkedVersion = released, newerCandidate = pick.Candidate ?? pick.HeldVersion }),
                cancellationToken);
        }

        if (pick.HeldVersion is not { } held || pick.HeldBy is not { } refusal)
            return;

        if (pick.Candidate is { } compatible)
        {
            LogPluginAutoUpdateSubscriptionTakes(logger, sub.Id, compatible, held, refusal.Detail);
            return;
        }

        if (sub.PendingApprovalVersion is not null)
            return;

        sub.SetPendingApproval(held, AutoUpdateHostGate.HoldAnomaliesJson(refusal.Reason, refusal.UpgradeHostCures), clock.UtcNow);
        await auditWriter.WriteAsync(new AuditEntry(null, AutoUpdateBlockedAction,
            AutoUpdateSubscriptionEntityType, sub.Id,
            new { sub.PluginTypeId, newVersion = held, reason = refusal.Reason, detail = refusal.Detail }),
            cancellationToken);
        if (refusal.UpgradeHostCures)
            logger.LogWarning(
                "Plugin auto-update: subscription {SubId} holds {Version} until the backend is upgraded — {Detail}",
                sub.Id, held, refusal.Detail);
        else
            logger.LogWarning(
                "Plugin auto-update: subscription {SubId} holds {Version}; no upgrade of this backend admits it, only a different release — {Detail}",
                sub.Id, held, refusal.Detail);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} waiting for the update to {Rolling} before {Version}")]
    private static partial void LogPluginAutoUpdateSubscriptionWaitingForRollingUpdate(ILogger logger, Guid subId, string rolling, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} takes {Version} on a later pass: {Reason}")]
    private static partial void LogPluginAutoUpdateSubscriptionWaiting(ILogger logger, Guid subId, string version, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} parked {Version}; the install reported {Anomalies}.")]
    private static partial void LogPluginAutoUpdateSubscriptionParked(ILogger logger, Guid subId, string version, string anomalies);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} takes {Compatible}; {Held} waits — {Detail}")]
    private static partial void LogPluginAutoUpdateSubscriptionTakes(ILogger logger, Guid subId, string compatible, string held, string detail);

    private sealed class AutoUpdatePass(
        Guid repositoryId,
        List<PluginRepositoryRelease> releases,
        Dictionary<string, PluginInstallation> installations,
        AutoUpdateRolloutLedger rollouts)
    {
        public Guid RepositoryId => repositoryId;

        public List<PluginRepositoryRelease> Releases => releases;

        public Dictionary<string, PluginRepositoryRelease> ReleasesByVersion { get; } =
            releases.ToDictionary(r => r.Version, r => r, StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, PluginInstallation> Installations => installations;

        public AutoUpdateRolloutLedger Rollouts => rollouts;
    }
}
