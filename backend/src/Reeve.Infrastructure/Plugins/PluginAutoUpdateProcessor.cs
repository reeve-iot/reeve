using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginAutoUpdateProcessor(
    ReeveDbContext db,
    IAuditWriter auditWriter,
    ISystemClock clock,
    ILogger<PluginRepositoryService> logger,
    IHostBuildConsensus hostBuilds,
    IPluginRollFleetGate rollFleet,
    IActivePluginUpdates activeUpdates,
    Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime,
    PluginsOptions options,
    PluginReleaseInstaller installer,
    PluginUpdateSnapshots snapshots,
    PluginWorkloadUpdateStager stager)
{
    private const string AutoUpdateSubscriptionEntityType = "PluginAutoUpdateSubscription";

    private const string AutoUpdateBlockedAction = "plugin.autoupdate.blocked";

    public async Task ProcessAutoUpdateSubscriptionsAsync(
        Guid repositoryId, CancellationToken cancellationToken, CancellationToken syncLockLost = default)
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

        var versionsByRelease = releases.ToDictionary(r => r.Version, r => r, StringComparer.OrdinalIgnoreCase);

        var installations = await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken);
        var rollouts = new AutoUpdateRolloutLedger(activeUpdates, auditWriter, logger, clock, options.AutoUpdateMaxAttempts);
        HostBuildSplit? hostBuildSplit = null;
        var hostBuildsRead = false;
        string? fleetRefusal = null;
        var fleetRead = false;

        foreach (var sub in subscriptions)
        {
            if (syncLockLost.IsCancellationRequested)
            {
                logger.LogInformation("Plugin auto-update: the sync lock was lost; the remaining subscriptions wait for the next pass.");
                break;
            }

            sub.RecordCheck(clock.UtcNow);

            var baseline = AutoUpdateMatcher.Higher(
                sub.BaselineVersion,
                PluginInstallationPrecedence.Pick(installations, sub.PluginTypeId)?.InstalledVersion);

            if (!await TryBookRolloutAsync(sub, () => rollouts.SettleAsync(sub, baseline, cancellationToken), cancellationToken)) continue;

            if (sub.PendingApprovalVersion is { } supersededPark
                && !AutoUpdateMatcher.Permits(sub.Mode, baseline, supersededPark))
            {
                sub.ClearPendingApproval();
                await auditWriter.WriteAsync(new AuditEntry(null, "plugin.autoupdate.park_superseded",
                    AutoUpdateSubscriptionEntityType, sub.Id,
                    new { sub.PluginTypeId, parkedVersion = supersededPark, baselineVersion = baseline }),
                    cancellationToken);
            }

            var pick = AutoUpdateHostGate.Pick(sub.Mode, baseline, releases, sub.PluginTypeId, hostRuntime);
            await ReconcileHostHoldAsync(sub, pick, cancellationToken);

            var candidate = pick.Candidate;
            if (candidate == null) continue;

            if (!await TryBookRolloutAsync(sub, () => rollouts.AdmitCandidateAsync(sub, candidate, cancellationToken), cancellationToken)) continue;

            var release = versionsByRelease[candidate];
            var attemptStartedUtc = clock.UtcNow;
            var carried = UnsavedWork.Mark(db);
            try
            {
                if (!hostBuildsRead)
                {
                    hostBuildSplit = await hostBuilds.FindSplitAsync(cancellationToken);
                    hostBuildsRead = true;
                }

                if (hostBuildSplit is not null)
                {
                    LogPluginAutoUpdateSubscriptionWaitingForHostBuild(logger, sub.Id, candidate, hostBuildSplit.Description);
                    continue;
                }

                if (!fleetRead)
                {
                    rollFleet.TryRefuse(out fleetRefusal);
                    fleetRead = true;
                }

                if (fleetRefusal is not null && PluginReleaseManifest.ParseManifest(release.ManifestJson, logger).Deployment is not null)
                {
                    LogPluginAutoUpdateSubscriptionSkipping(logger, sub.Id, candidate, fleetRefusal);
                    continue;
                }

                if (await activeUpdates.ForTypeAsync(sub.PluginTypeId, cancellationToken) is { } rolling
                    && !string.Equals(rolling.ToVersion, candidate, StringComparison.Ordinal))
                {
                    if (rolling.IsProgressing(clock.UtcNow))
                    {
                        LogPluginAutoUpdateSubscriptionWaitingForRollingUpdate(logger, sub.Id, rolling.ToVersion, candidate);
                    }
                    else
                    {
                        await rollouts.ReportStalledAsync(sub, candidate, rolling, cancellationToken);
                    }

                    continue;
                }

                var parkPrevious  = await snapshots.BuildPreviousSnapshotAsync(repositoryId, sub.PluginTypeId, candidate, cancellationToken);
                var parkCandidate = await snapshots.BuildCandidateSnapshotForVersionAsync(
                    repositoryId, candidate, cancellationToken,
                    parkPrevious?.SignatureStatus == SignatureStatus.Verified ? parkPrevious.VerifyingPublicKeyMlDsa65 : null);
                var parkAnomalies = parkCandidate is null
                    ? new List<PluginUpdateAnomaly>()
                    : PluginUpdateAnomalyDetector.Detect(parkPrevious, parkCandidate).ToList();
                parkAnomalies.AddRange(await snapshots.SourceChangeAnomaliesAsync(repositoryId, sub.PluginTypeId, cancellationToken));

                var priorGrant = Reeve.Domain.Entities.DeploymentGrantPrecedence.ForSource(
                    await db.PluginGrants.AsNoTracking()
                        .Where(g => g.RepositoryId == repositoryId).ToListAsync(cancellationToken),
                    repositoryId, sub.PluginTypeId);
                var installedReleaseGrant = priorGrant?.GrantOfInstalledRelease();
                var installation = PluginInstallationPrecedence.Pick(installations, sub.PluginTypeId);
                var candidatePermissions = await snapshots.RequestedPermissionsForVersionAsync(repositoryId, candidate, cancellationToken);
                var installedPermissions = await AutoUpdateHostChange.InstalledRequestAsync(db, installation, logger, cancellationToken);
                IReadOnlyCollection<string> carriedDeviceTypes = installedReleaseGrant?.DeviceTypes ?? [];
                if (candidatePermissions is not null)
                {
                    if (AutoUpdateApprovedGrant.UnattendedDeviceTypes(carriedDeviceTypes, installedPermissions, candidatePermissions) is { } kept)
                        carriedDeviceTypes = kept;
                    else
                        parkAnomalies.Add(AutoUpdateApprovedGrant.DeviceTypesNeedChoice(installedPermissions, candidatePermissions));
                }

                var request = new InstallPluginFromRepositoryRequest(
                    Version: candidate,
                    DisplayName: sub.PluginTypeId,
                    IsEnabled: false,
                    GrantedPermissions: installedReleaseGrant?.Codes.ToList() ?? new List<string>(),
                    GrantedDeviceTypes: carriedDeviceTypes.ToList(),
                    GrantedHosts: installedReleaseGrant?.Hosts.ToList() ?? new List<string>(),
                    InstanceId: (await PluginInstallLocks.OldestInstanceAsync(db, sub.PluginTypeId, cancellationToken))?.Id);

                var requiredMissingForCandidate = candidatePermissions is null
                    ? Array.Empty<string>()
                    : PluginReleaseManifest.MissingRequiredCodes(candidatePermissions, PluginReleaseManifest.DeriveEffectiveGrant(
                        candidatePermissions, request.GrantedPermissions, request.GrantedDeviceTypes, request.GrantedHosts).Codes);
                if (requiredMissingForCandidate.Count > 0)
                    parkAnomalies.Add(new PluginUpdateAnomaly(
                        PluginRequiredPermissionsMissingException.RequiredPermissionsMissingReason, PluginAnomalySeverity.Warning,
                        null, string.Join(",", requiredMissingForCandidate)));

                if (candidatePermissions is not null
                    && AutoUpdateHostChange.Judge(
                        sub.PluginTypeId, installedPermissions, request.GrantedHosts ?? [],
                        candidatePermissions.Hosts, logger) is { } hostsChanged)
                    parkAnomalies.Add(hostsChanged);

                var sameVersion = string.Equals(sub.PendingApprovalVersion, candidate, StringComparison.Ordinal);
                var holdJson = sameVersion
                    ? AutoUpdateParkAnomalies.Refresh(sub.PendingApprovalAnomaliesJson, parkAnomalies)
                    : parkAnomalies.Count > 0 ? AutoUpdateParkAnomalies.Serialize(parkAnomalies) : null;
                if (holdJson is not null)
                {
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

                if (parkAnomalies.Count > 0 || AutoUpdateParkAnomalies.AwaitsOperator(sub, candidate))
                    continue;

                if (sameVersion && AutoUpdateParkAnomalies.Codes(sub.PendingApprovalAnomaliesJson).Contains(PluginRepositoryService.WorkloadUpdateRefusedReason))
                    continue;

                if (await stager.ParkedBeforeStagingAsync(sub, release, cancellationToken))
                    continue;

                var priorVersion = PluginInstallationPrecedence.Pick(installations, sub.PluginTypeId)?.InstalledVersion
                    ?? sub.LastAppliedVersion ?? sub.BaselineVersion;
                var installed = await installer.InstallWithLockAsync(
                    actorUserId: await SystemAdminUserResolver.ResolveAsync(db, cancellationToken),
                    repositoryId: repositoryId,
                    request: request,
                    isAutoUpdate: true,
                    cancellationToken: cancellationToken);

                await rollouts.RecordInstallReturnedAsync(sub, candidate, priorVersion, attemptStartedUtc, installed, cancellationToken);

                await db.SaveChangesAsync(cancellationToken);
            }
            catch (PluginOperationAbandonedException ex)
            {
                LogPluginAutoUpdateSubscriptionStopped(logger, ex, sub.Id);
                carried.DiscardSince(db);
                await rollouts.AdoptStartedRolloutAsync(sub, candidate, attemptStartedUtc, cancellationToken);
                break;
            }
            catch (PluginInstallFailedException ex) when (ex.Reason == PluginRepositoryService.WorkloadUpdateRefusedReason && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Plugin auto-update: subscription {SubId} parked {Version}: the workload update was refused.", sub.Id, candidate);
                carried.DiscardSince(db);
                await rollouts.AdoptStartedRolloutAsync(sub, candidate, attemptStartedUtc, cancellationToken);
                var refusedJson = AutoUpdateParkAnomalies.Serialize(
                    [new PluginUpdateAnomaly(PluginRepositoryService.WorkloadUpdateRefusedReason, PluginAnomalySeverity.Critical, null, ex.Message)]);
                sub.SetPendingApproval(candidate, refusedJson, clock.UtcNow);
                await auditWriter.WriteAsync(new AuditEntry(null, AutoUpdateBlockedAction,
                    AutoUpdateSubscriptionEntityType, sub.Id,
                    new { sub.PluginTypeId, newVersion = candidate, anomalies = new[] { PluginRepositoryService.WorkloadUpdateRefusedReason }, reason = ex.Message }),
                    cancellationToken);
            }
            catch (PluginInstallRequiresConfirmationException ex) when (!cancellationToken.IsCancellationRequested)
            {
                carried.DiscardSince(db);
                var reported = ex.Anomalies.Select(a => new PluginUpdateAnomaly(a.Code, a.Severity, a.Previous, a.Candidate)).ToList();
                var sameVersion = string.Equals(sub.PendingApprovalVersion, candidate, StringComparison.Ordinal);
                var holdJson = sameVersion
                    ? AutoUpdateParkAnomalies.Refresh(sub.PendingApprovalAnomaliesJson, reported)
                    : AutoUpdateParkAnomalies.Serialize(reported);
                if (logger.IsEnabled(LogLevel.Information))
                {
                    var anomalies = string.Join(", ", reported.Select(a => a.Code));
                    LogPluginAutoUpdateSubscriptionParked(logger, sub.Id, candidate, anomalies);
                }
                if (holdJson is not null)
                {
                    sub.SetPendingApproval(candidate, holdJson,
                        sameVersion ? sub.PendingApprovalDetectedUtc ?? clock.UtcNow : clock.UtcNow);
                    await auditWriter.WriteAsync(new AuditEntry(null, AutoUpdateBlockedAction,
                        AutoUpdateSubscriptionEntityType, sub.Id,
                        new { sub.PluginTypeId, newVersion = candidate, anomalies = AutoUpdateParkAnomalies.Codes(holdJson) }),
                        cancellationToken);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                var reason = ex switch
                {
                    PluginInstallFailedException pife => pife.Reason,
                    Reeve.Application.Workloads.WorkloadProviderSwitchPendingException => Reeve.Application.Workloads.WorkloadProviderSwitchPendingException.ErrorCode,
                    _ => "auto_update_error",
                };
                logger.LogWarning(ex, "Plugin auto-update: subscription {SubId} apply failed ({Reason}).", sub.Id, reason);
                carried.DiscardSince(db);
                await rollouts.AdoptStartedRolloutAsync(sub, candidate, attemptStartedUtc, cancellationToken);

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
        }

        await db.SaveChangesAsync(cancellationToken);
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

    private async Task<bool> TryBookRolloutAsync(
        PluginAutoUpdateSubscription sub, Func<Task<bool>> step, CancellationToken cancellationToken)
    {
        try
        {
            return await step();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Plugin auto-update: subscription {SubId} could not book its rollout; it is looked at again next pass.", sub.Id);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} waiting with {Version} — {Split}")]
    private static partial void LogPluginAutoUpdateSubscriptionWaitingForHostBuild(ILogger logger, Guid subId, string version, string split);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} skipping {Version} — {Refusal}")]
    private static partial void LogPluginAutoUpdateSubscriptionSkipping(ILogger logger, Guid subId, string version, string refusal);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} waiting for the update to {Rolling} before {Version}")]
    private static partial void LogPluginAutoUpdateSubscriptionWaitingForRollingUpdate(ILogger logger, Guid subId, string rolling, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} stopped at a step boundary; the next pass resumes it.")]
    private static partial void LogPluginAutoUpdateSubscriptionStopped(ILogger logger, Exception exception, Guid subId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} parked {Version}; the install reported {Anomalies}.")]
    private static partial void LogPluginAutoUpdateSubscriptionParked(ILogger logger, Guid subId, string version, string anomalies);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} takes {Compatible}; {Held} waits — {Detail}")]
    private static partial void LogPluginAutoUpdateSubscriptionTakes(ILogger logger, Guid subId, string compatible, string held, string detail);
}
