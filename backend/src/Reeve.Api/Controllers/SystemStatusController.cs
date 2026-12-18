using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Api.Diagnostics;
using Reeve.Api.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Alerts;
using Reeve.Application.Bootstrap;
using Reeve.Application.Common;
using Reeve.Application.Configuration;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Versioning;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Alerts;
using Reeve.Domain.Permissions;
using Reeve.Cluster.AspNetCore;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Workloads.Abstractions;

namespace Reeve.Api.Controllers;

[ApiController]
[Route("api/system")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
public sealed class SystemStatusController(
    IReplicaBootStateStore bootState,
    IReplicaRosterReader rosterReader,
    IRunningReplicas runningReplicas,
    IRecoveryReplicaIdentity recoveryIdentity,
    IReplicaRequestRelay relay,
    IHostBuildConsensus hostBuildConsensus,
    IAuditWriter auditWriter,
    IAlertQuery alerts,
    ReeveDbContext db,
    DataProtectionKekContext kekContext,
    SecretDiagnosticsSnapshot secretDiagnostics,
    IAppVersionProvider appVersion,
    IWorkloadSessionRegistry sessions,
    IWorkloadSessionDiagnosticsReader sessionDiagnostics,
    IWorkloadInstanceRepository workloadInstances,
    SystemStatusWorkloadVolumes workloadVolumes,
    IOptions<TlsOptions> tlsOptions,
    IReadOnlyDictionary<string, VaultProviderOptions> secretProviderOptions,
    StartupLogBuffer logBuffer,
    IPluginHealthView pluginHealth,
    Reeve.Infrastructure.Devices.DeviceAttentionReader deviceAttention,
    Reeve.Application.Configuration.IManagedFeatures managedFeatures,
    Reeve.Application.Configuration.IManagedConfigurationErrors configurationErrors,
    ILogger<SystemStatusController> logger,
    Reeve.Application.Configuration.IDeploymentCapabilities deploymentCapabilities,
    Reeve.Application.Configuration.IDeclaredCapabilities declaredCapabilities,
    Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime,
    Reeve.Infrastructure.Plugins.IPluginInstanceManager plugins,
    Reeve.Application.Configuration.Snapshots.IAppliedSnapshotStatusReader? snapshotStatus = null) : ReeveControllerBase
{
    private const string ClusterKey = "cluster";
    private const string CertificatesKey = "certificates";
    private const string UnavailableValue = "Unavailable";
    private const string DevicesKey = "devices";

    private const string LogsRelayKind = ReplicaLogsRelayHandler.Kind;
    private const int MaxLogLines = 500;
    private static readonly TimeSpan ExpiryWarning = TimeSpan.FromDays(30);
    private static readonly JsonSerializerOptions RelayJson = new(JsonSerializerDefaults.Web);
    private Task<ReplicaRoster>? rosterTask;
    private Task<EnabledPluginHealth>? enabledPluginHealthTask;

    [HttpGet("status")]
    [AllowWhenFenced]
    [SkipReadIndex]
    [ProducesResponseType<SystemStatusResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<SystemStatusResponse>> Status(CancellationToken cancellationToken)
    {
        var permissions = User.FindAll(AuthenticationConstants.PermissionsClaim)
            .Select(claim => claim.Value).ToHashSet(StringComparer.Ordinal);
        var boxIds = SystemStatusBoxAccess.Filter(permissions);
        if (!TryGetCurrentUserId(out var userId))
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid access token."));

        var viewer = new AlertViewer(userId, permissions, User);
        var boxes = new List<SystemStatusBox>();
        var incomplete = new List<string>();
        var alertTally = await ReadAlertTallyAsync(viewer, cancellationToken);
        var attentionByKind = await ReadAttentionByKindAsync(viewer, cancellationToken);

        await AddPrimaryBoxesAsync(boxIds, viewer, attentionByKind, boxes, incomplete, cancellationToken);
        await AddSecondaryBoxesAsync(boxIds, permissions, viewer, attentionByKind, boxes, incomplete, cancellationToken);

        var ownFactBoxes = SystemStatusDecisions.OwnFactBoxes(boxes, SystemStatusDecisions.AlertOnlyBoxes);
        for (var index = 0; index < boxes.Count; index++)
            boxes[index] = attentionByKind is null ? SystemStatusHostedAlerts.WhenCountsAreUnavailable(boxes[index]) : SystemStatusHostedAlerts.Apply(boxes[index], attentionByKind);

        var incompleteReplicas = incomplete.Distinct(StringComparer.Ordinal).ToArray();
        var severityByKind = alertTally is not null && SystemStatusDecisions.NeedsSeverities(boxes, ownFactBoxes)
            ? await ReadSeverityByKindAsync(viewer, cancellationToken) : new Dictionary<string, AlertKindSeverities>(StringComparer.Ordinal);
        var ownFacts = SystemStatusDecisions.OwnFactSeverities(boxes, ownFactBoxes, attentionByKind, severityByKind);
        var statusLine = SystemStatusDecisions.WithIncomplete(SystemStatusDecisions.StatusLine(alertTally, ownFacts), incompleteReplicas, boxes);
        return await BuildResponseAsync(boxIds, statusLine, incompleteReplicas, boxes, cancellationToken);
    }

    private async Task AddPrimaryBoxesAsync(IReadOnlyList<string> boxIds, AlertViewer viewer,
        IReadOnlyDictionary<string, int>? attentionByKind, List<SystemStatusBox> boxes, List<string> incomplete, CancellationToken cancellationToken)
    {
        if (boxIds.Contains(ClusterKey, StringComparer.Ordinal))
        {
            var cluster = await ReadClusterAsync(viewer, cancellationToken, attentionByKind);
            boxes.Add(cluster.Box);
            incomplete.AddRange(cluster.Incomplete);
        }
        if (boxIds.Contains("plugins", StringComparer.Ordinal))
            boxes.Add(await ReadPluginStatusAsync(incomplete, cancellationToken));
        if (boxIds.Contains("workloads", StringComparer.Ordinal))
            boxes.Add(await ReadBoxSafelyAsync("workloads", () => ReadWorkloadVolumesAsync(attentionByKind, cancellationToken), cancellationToken));
        if (boxIds.Contains("gateway", StringComparer.Ordinal))
            boxes.Add(await ReadBoxSafelyAsync("gateway", () => ReadGatewayStatusAsync(cancellationToken), cancellationToken));
        if (boxIds.Contains("version", StringComparer.Ordinal))
        {
            var versionInfo = await ReadVersionConsensusAsync(cancellationToken);
            boxes.Add(new SystemStatusBox("version", versionInfo.State, versionInfo.Fact));
        }
    }

    private async Task AddSecondaryBoxesAsync(IReadOnlyList<string> boxIds, HashSet<string> permissions, AlertViewer viewer,
        IReadOnlyDictionary<string, int>? attentionByKind, List<SystemStatusBox> boxes, List<string> incomplete, CancellationToken cancellationToken)
    {
        if (boxIds.Contains("security", StringComparer.Ordinal))
            boxes.Add(await ReadBoxSafelyAsync("security", () => ReadKeyRingAsync(cancellationToken), cancellationToken));
        if (boxIds.Contains("secrets", StringComparer.Ordinal))
            boxes.Add(await ReadBoxSafelyAsync("secrets", () => ReadSecretProvidersAsync(incomplete, cancellationToken), cancellationToken));
        if (boxIds.Contains(CertificatesKey, StringComparer.Ordinal))
            boxes.Add(ReadCertificatesBoxSafely(permissions, cancellationToken));
        foreach (var id in SystemStatusDecisions.AlertListBoxes.Where(box => boxIds.Contains(box, StringComparer.Ordinal)))
            boxes.Add(await ReadBoxSafelyAsync(id, () => id == DevicesKey
                ? ReadDevicesBoxAsync(viewer, attentionByKind, cancellationToken)
                : ReadAlertBoxAsync(id, viewer, attentionByKind, cancellationToken), cancellationToken));
        if (boxIds.Contains("delivery", StringComparer.Ordinal))
            boxes.Add(await ReadBoxSafelyAsync("delivery", () => ReadDeliveryBoxAsync(cancellationToken), cancellationToken));
    }

    private SystemStatusBox ReadCertificatesBoxSafely(HashSet<string> permissions, CancellationToken cancellationToken)
    {
        try { return ReadCertificates(permissions); }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "System status could not read configured certificates.");
            return new SystemStatusBox(CertificatesKey, UnavailableValue, "Configured certificates are unavailable");
        }
    }

    private async Task<ActionResult<SystemStatusResponse>> BuildResponseAsync(IReadOnlyList<string> boxIds, string statusLine,
        string[] incompleteReplicas, List<SystemStatusBox> boxes, CancellationToken cancellationToken)
    {
        var managed = boxIds.Contains(ClusterKey, StringComparer.Ordinal) ? managedFeatures.Keys.ToArray() : [];
        var configurationError = managed.Length > 0 ? await ReadConfigurationErrorAsync(cancellationToken) : null;
        var appliedSnapshots = boxIds.Contains(ClusterKey, StringComparer.Ordinal) ? await ReadAppliedSnapshotsAsync(cancellationToken) : null;
        var afterRestart = boxIds.Contains(ClusterKey, StringComparer.Ordinal) ? ReadCapabilitiesAfterRestart() : null;
        var showsCapabilities = (managed.Length > 0 && deploymentCapabilities.IsManaged) || afterRestart is not null;
        return Ok(new SystemStatusResponse(
            statusLine, appVersion.InformationalVersion, hostRuntime.SdkVersion.ToString(), incompleteReplicas, boxes)
        {
            ManagedFeatures = managed.Length > 0 ? managed : null,
            Capabilities = showsCapabilities ? CapabilitiesOf(deploymentCapabilities) : null,
            CapabilitiesAfterRestart = afterRestart is null ? null : CapabilitiesOf(afterRestart),
            ConfigurationError = configurationError is null
                ? null
                : new SystemConfigurationError(configurationError.Feature, configurationError.Reason, configurationError.AtUtc),
            AppliedSnapshots = appliedSnapshots,
        });
    }

    private IDeploymentCapabilities? ReadCapabilitiesAfterRestart()
    {
        try
        {
            return declaredCapabilities.AfterRestart;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "System status could not read the declared capability switches.");
            return null;
        }
    }

    private static SystemCapabilities CapabilitiesOf(IDeploymentCapabilities capabilities) => new()
    {
        CSharpScripting = capabilities.IsOn(CapabilitySwitches.CSharpScripting),
        PluginInstall = capabilities.IsOn(CapabilitySwitches.PluginInstall),
        PrivilegedInstall = capabilities.IsOn(CapabilitySwitches.PrivilegedInstall),
        CustomRepositories = capabilities.IsOn(CapabilitySwitches.CustomRepositories),
        WorkloadOperations = capabilities.IsOn(CapabilitySwitches.WorkloadOperations),
        HostOperations = capabilities.IsOn(CapabilitySwitches.HostOperations),
        AccountSelfService = capabilities.IsOn(CapabilitySwitches.AccountSelfService),
        PersonalAccessTokens = capabilities.IsOn(CapabilitySwitches.PersonalAccessTokens),
        UserManagement = capabilities.IsOn(CapabilitySwitches.UserManagement),
        SecretReveal = capabilities.IsOn(CapabilitySwitches.SecretReveal),
        DiagnosticLogs = capabilities.IsOn(CapabilitySwitches.DiagnosticLogs),
    };

    internal async Task<IReadOnlyList<SystemAppliedSnapshot>?> ReadAppliedSnapshotsAsync(CancellationToken cancellationToken)
    {
        if (snapshotStatus is null) return null;
        try
        {
            var roster = await ReadRosterAsync(cancellationToken);
            var heads = await snapshotStatus.ReadAsync(cancellationToken);
            var reporting = roster.Reports.Where(pair => pair.Value.DeclaredSnapshots is not null).OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
            var features = heads.Select(head => head.Feature)
                .Concat(reporting.SelectMany(pair => pair.Value.DeclaredSnapshots!.Select(status => status.Feature)))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (features.Length == 0) return null;
            return features.Select(feature => AppliedSnapshotOf(feature, heads, reporting, roster)).ToArray();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "System status could not read the applied snapshots.");
            return null;
        }
    }

    private static SystemAppliedSnapshot AppliedSnapshotOf(string feature,
        IReadOnlyList<Reeve.Application.Configuration.Snapshots.AppliedSnapshotFeatureStatus> heads,
        KeyValuePair<string, ReplicaStatusReport>[] reporting, ReplicaRoster roster)
    {
        var head = heads.FirstOrDefault(item => item.Feature == feature);
        var released = head?.ReleasedBy is not null;
        var replicas = reporting.Select(pair => AppliedSnapshotReplicaOf(feature, released, pair)).ToArray();
        return new SystemAppliedSnapshot(
            feature, DeclaredSnapshotSelection.MostDeclaredByRunning(feature, roster.Agreeing, roster.Reports),
            head?.Active is { } active ? new SystemAppliedSnapshotActive(active.Version, active.Sha, active.ActivatedAtUtc) : null,
            head is { PendingSha: { } pendingSha, PendingCode: { } code, PendingReason: { } reason, PendingSinceUtc: { } since }
                ? new SystemAppliedSnapshotPending(pendingSha, code, reason, since) : null,
            head is { EffectsError: { } error, EffectsFailingSinceUtc: { } failingSince } ? new SystemAppliedSnapshotEffects(error, failingSince) : null,
            head is { ReleasedBy: { } by, ReleasedAtUtc: { } at } ? new SystemAppliedSnapshotReleased(by, at) : null,
            replicas);
    }

    private static SystemAppliedSnapshotReplica AppliedSnapshotReplicaOf(string feature, bool released, KeyValuePair<string, ReplicaStatusReport> pair)
    {
        var status = pair.Value.DeclaredSnapshots!.FirstOrDefault(item => item.Feature == feature);
        var error = status is null ? (released ? null : "The replica does not declare the feature")
            : status.Error ?? (status.UnresolvedReferences.Count > 0
                ? "Cannot resolve " + string.Join(", ", status.UnresolvedReferences.Select(item => $"{item.Field} ({item.Reference})"))
                : null);
        return new SystemAppliedSnapshotReplica(pair.Key, status?.Sha, error);
    }

    private async Task<ManagedConfigurationError?> ReadConfigurationErrorAsync(CancellationToken cancellationToken)
    {
        try
        {
            var roster = await ReadRosterAsync(cancellationToken);
            return roster.Reports.Values.SelectMany(report => report.ManagedConfigurationErrors ?? [])
                .Concat(configurationErrors.Open).MaxBy(error => error.AtUtc);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "System status could not read the managed configuration errors of the replicas.");
            return configurationErrors.Open.MaxBy(error => error.AtUtc);
        }
    }

    private async Task<IReadOnlyDictionary<string, int>?> ReadAttentionByKindAsync(AlertViewer viewer, CancellationToken cancellationToken)
    {
        try { return await alerts.CountAttentionByKindAsync(viewer, cancellationToken); }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "System status could not count the alerts that need attention.");
            return null;
        }
    }

    private async Task<SystemStatusBox> ReadDeliveryBoxAsync(CancellationToken cancellationToken)
    {
        var settings = await AlertDeliverySettings.ReadAsync(db, cancellationToken);
        var sinkCount = (await AlertDeliverySinks.ExistingAsync(db, settings.SinkInstanceIds, cancellationToken)).Count;
        var lastFailure = await db.AlertDeliveryOutbox.AsNoTracking()
            .Where(row => row.State == "Failed" && row.CompletedAtUtc != null)
            .MaxAsync(row => row.CompletedAtUtc, cancellationToken);
        return new SystemStatusBox("delivery", "Ok", SystemStatusDecisions.DeliveryFact(sinkCount, settings.MinSeverity.ToString(), lastFailure));
    }

    [HttpDelete("replicas/{replicaId}")]
    [Authorize(Policy = PermissionCodes.HomeManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> RemoveReplica(string replicaId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(replicaId) || replicaId.Length > 100)
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Replica boot state was not found."));

        if (ReplicaIds.IsSelf(replicaId, recoveryIdentity))
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, "The current replica cannot be removed."));
        try
        {
            if ((await runningReplicas.ReadAsync(cancellationToken)).Contains(replicaId))
                return Conflict(CreateProblem(StatusCodes.Status409Conflict, "A replica that is running or fenced cannot be removed. A fenced replica whose pod is gone is cleared by the operator step in running-multiple-replicas.md, under \"Requests between replicas\"."));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Replica removal refused because the running replicas could not be read.");
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                CreateProblem(StatusCodes.Status503ServiceUnavailable, "Live replica membership is unavailable; no boot state was removed."));
        }

        var current = (await bootState.ReadAllAsync(cancellationToken)).FirstOrDefault(row =>
            string.Equals(row.ReplicaId, replicaId, StringComparison.Ordinal));
        if (current is null)
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Replica boot state was not found."));
        if (current is { ConsecutiveFailures: > 0, LastFailureUtc: { } failedAt }
            && failedAt >= DateTimeOffset.UtcNow.AddMinutes(-2))
            return Conflict(CreateProblem(StatusCodes.Status409Conflict, "A recently failing replica cannot be removed."));

        return await bootState.RemoveIfUnchangedAsync(current, cancellationToken)
            ? await AuditReplicaRemovedAsync(replicaId, cancellationToken)
            : Conflict(CreateProblem(StatusCodes.Status409Conflict, "Replica boot state changed while removal was in progress."));
    }

    [HttpGet("replicas/{replicaId}/logs")]
    [AllowWhenFenced]
    [SkipReadIndex]
    [Authorize(Policy = PermissionCodes.HomeManage)]
    [ProducesResponseType<SystemReplicaLogsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<SystemReplicaLogsResponse>> Logs(
        string replicaId, [FromQuery] int count = 200, CancellationToken cancellationToken = default)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.DiagnosticLogs, CapabilityCaller.Actor, "Reading the host log is refused.");
        var capped = count <= 0 ? 0 : Math.Min(count, MaxLogLines);
        if (replicaId.Length > 100 || string.IsNullOrWhiteSpace(replicaId))
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "No running replica has that id."));
        if (ReplicaIds.IsSelf(replicaId, recoveryIdentity))
            return Ok(ReadLocalLogs(replicaId, capped));

        bool running;
        try
        {
            running = (await runningReplicas.ReadAsync(cancellationToken)).Contains(replicaId);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Could not read the running replicas for the log request of {ReplicaId}.", LogValue.Safe(replicaId));
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                CreateProblem(StatusCodes.Status503ServiceUnavailable, "Replica log relay is unavailable."));
        }
        if (!running)
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "No running replica has that id."));

        var payload = JsonSerializer.Serialize(new ReplicaLogsRequest(replicaId, capped), RelayJson);
        var outcome = await relay.SendToReplicaAsync(replicaId, LogsRelayKind, payload, TimeSpan.FromSeconds(5), cancellationToken);
        if (outcome is ReplicaRelayOutcome.Answered { Reply: var json })
        {
            var response = JsonSerializer.Deserialize<SystemReplicaLogsResponse>(json, RelayJson);
            if (response is not null && string.Equals(response.ReplicaId, replicaId, StringComparison.Ordinal))
                return Ok(response);
        }
        return StatusCode(StatusCodes.Status503ServiceUnavailable,
            CreateProblem(StatusCodes.Status503ServiceUnavailable, "The named replica did not return its logs."));
    }

    internal SystemReplicaLogsResponse ReadLocalLogs(string replicaId, int count)
    {
        var lines = logBuffer.GetRecent(count, out var truncated)
            .Select(entry => new RecoveryLogEntry(entry.TimestampUtc, entry.Level, entry.Message, entry.Exception))
            .ToArray();
        return new SystemReplicaLogsResponse(replicaId, lines, truncated);
    }

    internal async Task<(SystemStatusBox Box, IReadOnlyList<string> Incomplete)> ReadClusterAsync(
        AlertViewer viewer, CancellationToken cancellationToken, IReadOnlyDictionary<string, int>? attentionByKind = null)
    {
        ReplicaRoster roster;
        try { roster = await ReadRosterAsync(cancellationToken); }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "System status could not read the cluster status or boot state.");
            return (new SystemStatusBox(ClusterKey, UnavailableValue, "Cluster state is unavailable"), []);
        }
        var reports = roster.Reports;

        var replicas = ClusterReplicas(roster, reports);
        var missing = roster.Silent;
        var expectedCount = replicas.Count(replica => replica.ExpectedToReport);
        var stoppedCount = replicas.Length - expectedCount;
        var healthyCount = replicas.Count(replica => replica.BootState == "Running");
        var safeModeCount = replicas.Count(replica => replica.SafeMode == true);
        var failingBoots = replicas.Count(replica => replica.ConsecutiveFailures > 0 && replica.RefusalReason is null);
        var recentRefusals = replicas.Count(replica => replica.RefusalReason is not null && roster.RefusalOf(replica.ReplicaId)!.Recent);
        int conflicts;
        try
        {
            conflicts = await CountReplicaIdConflictsAsync(viewer, attentionByKind, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "System status could not read cluster alerts.");
            return (new SystemStatusBox(ClusterKey, UnavailableValue, "Cluster alerts are unavailable"), missing);
        }
        var hasReplicaProblems = safeModeCount > 0 || failingBoots > 0;
        var fact = ClusterFact(hasReplicaProblems, recentRefusals, healthyCount, expectedCount, stoppedCount);
        if (conflicts > 0)
            fact = hasReplicaProblems ? $"{fact}, with a replica ID conflict" : "Replica ID conflict";
        return (new SystemStatusBox(ClusterKey, SystemStatusDecisions.ClusterState(safeModeCount, failingBoots, conflicts, recentRefusals), fact,
            new SystemClusterDetail(replicas)), missing);
    }

    private SystemStatusReplica[] ClusterReplicas(ReplicaRoster roster, IReadOnlyDictionary<string, ReplicaStatusReport> reports)
    {
        var rowById = roster.BootRows.ToDictionary(row => row.ReplicaId, StringComparer.Ordinal);
        return roster.Candidates.Select(id =>
        {
            rowById.TryGetValue(id, out var row);
            reports.TryGetValue(id, out var report);
            var member = roster.Members.FirstOrDefault(live => live.ReplicaId == id);
            var running = roster.Running.Contains(id) || ReplicaIds.IsSelf(id, recoveryIdentity);
            var refusal = running ? null : roster.RefusalOf(id);
            return new SystemStatusReplica(id,
                BootStateOf(running, row is null, refusal is not null, row is not null && row.ConsecutiveFailures > 0),
                row?.ConsecutiveFailures ?? 0, row?.LastFailureUtc, row?.LastFailureReason,
                report?.BuildVersion ?? member?.Version, report?.SafeMode, report?.SafeModeReason, report?.ReportedAtUtc,
                roster.IsExpected(id), ReplicaRoster.LastSeenLive(row, member), report?.HeldUnitKinds ?? [], refusal?.Reason);
        }).ToArray();
    }

    private static string BootStateOf(bool running, bool unknown, bool refused, bool failed) =>
        running ? "Running" : unknown ? "Unknown" : refused ? "Refused" : failed ? "Failed" : "Stopped";

    private async Task<int> CountReplicaIdConflictsAsync(AlertViewer viewer, IReadOnlyDictionary<string, int>? attentionByKind, CancellationToken cancellationToken) =>
        attentionByKind is not null
            ? attentionByKind.GetValueOrDefault("cluster.replica_id_conflict")
            : (await alerts.ListAsync(viewer,
                new AlertListQuery(Box: AlertBox.Cluster, Kind: "cluster.replica_id_conflict", NeedsAttention: true, Limit: 1), cancellationToken)).AttentionCount;

    private static string ClusterFact(bool hasReplicaProblems, int recentRefusals, int healthyCount, int expectedCount, int stoppedCount) =>
        hasReplicaProblems ? "Replicas in safe mode or failing boots"
            : recentRefusals > 0 ? "Replicas refused to start by the build window" : $"{healthyCount} of {SystemStatusDecisions.ReplicaCount(expectedCount)} running" + (stoppedCount > 0 ? $" · {stoppedCount} stopped" : "");

    private async Task<SystemStatusBox> ReadKeyRingAsync(CancellationToken cancellationToken)
    {
        var xmlRows = await db.DataProtectionKeys.AsNoTracking().Select(row => row.Xml).ToArrayAsync(cancellationToken);
        var oldest = DataProtectionKekEnvelope.OldestReferencedVersion(xmlRows);
        var wrapped = xmlRows.Where(xml => !string.IsNullOrWhiteSpace(xml)).Count(xml =>
        {
            try { return DataProtectionKekEnvelope.IsWrapped(System.Xml.Linq.XElement.Parse(xml!)); }
            catch (System.Xml.XmlException) { return false; }
        });
        var currentVersion = kekContext.Current?.Version;
        var older = currentVersion is null ? 0 : xmlRows.Count(xml =>
        {
            if (string.IsNullOrWhiteSpace(xml)) return false;
            try
            {
                var element = System.Xml.Linq.XElement.Parse(xml);
                return DataProtectionKekEnvelope.TryReadVersion(element, out var version) && version is not null && version != currentVersion;
            }
            catch (System.Xml.XmlException) { return false; }
        });
        var posture = currentVersion is null ? "BuiltIn" : "Wrapped";
        var activeDisplay = currentVersion is null ? null : DataProtectionKekEnvelope.DescribeVersion(currentVersion);
        var oldestDisplay = oldest is null ? null : DataProtectionKekEnvelope.DescribeVersion(oldest);
        return new SystemStatusBox("security", SystemStatusDecisions.KeyRingState(older),
            currentVersion is null ? "Built-in key ring" : $"Wrapped by provider key, version {activeDisplay}",
            new SystemKeyRingDto(posture, activeDisplay, oldestDisplay, xmlRows.Length, wrapped, older));
    }

    internal async Task<SystemStatusBox> ReadSecretProvidersAsync(ICollection<string> incomplete, CancellationToken cancellationToken)
    {
        var roster = await ReadRosterAsync(cancellationToken);
        var reports = roster.Reports;
        var silent = roster.Silent;
        foreach (var id in silent) incomplete.Add(id);
        var providers = reports.Values.SelectMany(report => report.SecretProviders.Select(provider => new
        {
            report.ReplicaId,
            provider.ProviderId,
            provider.Status,
            provider.Reason,
            provider.CheckedAtUtc,
        })).ToArray();
        var newestScan = reports.Values
            .Where(report => report.UnresolvedSecretReferences.HasValue && report.UnresolvedSecretReferencesScannedAtUtc.HasValue)
            .OrderByDescending(report => report.UnresolvedSecretReferencesScannedAtUtc)
            .FirstOrDefault();
        var unresolved = newestScan?.UnresolvedSecretReferences ?? secretDiagnostics.UnresolvedReferenceCount ?? 0;
        var providerGroups = providers.GroupBy(provider => provider.ProviderId, StringComparer.Ordinal).ToArray();
        var unhealthy = providerGroups.Count(group => group.Any(provider => !string.Equals(provider.Status, SecretProviderStatus.Healthy, StringComparison.OrdinalIgnoreCase)));
        var state = SystemStatusDecisions.ReportBoxState(true, 0, unhealthy);
        var missingReports = silent.Count;
        var fact = missingReports > 0 ? $"Status reports missing from {SystemStatusDecisions.ReplicaCount(missingReports)}"
            : providerGroups.Length > 0 ? $"{providerGroups.Length - unhealthy} of {SystemStatusDecisions.Count(providerGroups.Length, "provider")} healthy"
            : reports.Values.All(report => report.SecretProvidersKnown) ? "No external secret provider"
            : "Secret provider health not checked yet";
        return new SystemStatusBox("secrets", state, fact,
            new SystemSecretsDetail(providers.Select(provider => new SystemSecretProviderStatus(provider.ReplicaId,
                provider.ProviderId, provider.Status, provider.Reason, provider.CheckedAtUtc)).ToArray(), unresolved,
                newestScan?.UnresolvedSecretReferencesScannedAtUtc ?? secretDiagnostics.UnresolvedReferencesAsOf));
    }

    internal async Task<SystemStatusBox> ReadPluginStatusAsync(ICollection<string> incomplete, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> silent;
        IReadOnlyDictionary<string, ReplicaStatusReport> reports;
        try
        {
            var roster = await ReadRosterAsync(cancellationToken);
            reports = roster.Reports;
            silent = roster.Silent;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "System status could not read plugin reports.");
            return new SystemStatusBox("plugins", UnavailableValue, "Plugin reports are unavailable");
        }
        foreach (var id in silent) incomplete.Add(id);
        var faults = reports.Values.SelectMany(report => report.FaultedPlugins.Select(plugin => new
        {
            report.ReplicaId,
            plugin.InstanceId,
            plugin.PluginTypeId,
            plugin.Message,
        })).ToArray();
        var waiting = reports.Values.SelectMany(report => report.PluginsWaitingForSecret.Select(plugin => new
        {
            report.ReplicaId,
            plugin.InstanceId,
            plugin.Reason,
        })).ToArray();
        var enabledInstances = 0;
        SystemPluginHealthIssue[] unhealthy = [];
        var healthUnavailable = false;
        IReadOnlyDictionary<Guid, ComposedPluginHealth> supervised = new Dictionary<Guid, ComposedPluginHealth>();
        try
        {
            var fleet = await ReadEnabledPluginHealthAsync(cancellationToken);
            supervised = fleet.Health;
            enabledInstances = fleet.Health.Count;
            (faults, unhealthy) = SystemStatusDecisions.PluginLists(faults, waiting.Select(item => item.InstanceId).ToArray(), fleet.Health, fault => fault.InstanceId);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "System status could not read plugin instance health.");
            healthUnavailable = true;
        }
        var attentionCount = faults.Length + waiting.Length + unhealthy.Length;
        var state = healthUnavailable ? UnavailableValue : SystemStatusDecisions.ReportBoxState(true, 0, attentionCount);
        var affectedInstances = faults.Select(fault => fault.InstanceId).Concat(waiting.Select(item => item.InstanceId))
            .Concat(unhealthy.Select(item => item.InstanceId)).Distinct().Count();
        var missingReports = silent.Count;
        var fact = missingReports > 0 ? $"Status reports missing from {SystemStatusDecisions.ReplicaCount(missingReports)}"
            : healthUnavailable ? "Plugin instance health is unavailable"
            : $"{SystemStatusDecisions.Count(Math.Max(0, enabledInstances - affectedInstances), "instance")} healthy";
        if (faults.Length + waiting.Length > 0 && missingReports == 0)
            fact += $" · {faults.Length} faulted · {waiting.Length} waiting for secrets";
        if (unhealthy.Length > 0)
            fact += $" · {unhealthy.Length} unhealthy";
        return new SystemStatusBox("plugins", state, fact,
            new SystemPluginsDetail(faults.Select(fault => new SystemPluginFault(fault.ReplicaId, fault.InstanceId, fault.PluginTypeId, fault.Message) { SupervisorState = supervised.GetValueOrDefault(fault.InstanceId)?.SupervisorState }).ToArray(),
                waiting.Select(item => new SystemPluginSecretWait(item.ReplicaId, item.InstanceId, item.Reason)).ToArray()) { Unhealthy = unhealthy.Length == 0 ? null : unhealthy });
    }

    private async Task<SystemStatusBox> ReadWorkloadVolumesAsync(IReadOnlyDictionary<string, int>? attentionByKind, CancellationToken cancellationToken)
    {
        var instances = await workloadInstances.ListAllAsync(cancellationToken);
        var names = await ReadPluginNamesAsync(instances, cancellationToken);
        var details = await workloadVolumes.ReadAsync(instances.Select(instance => instance.Id).ToArray(), cancellationToken);
        var volumeCount = details.Sum(detail => detail.Volumes.Count);
        var attention = instances.Where(instance => SystemStatusDecisions.WorkloadNeedsAttention(instance.State.ToString())).ToArray();
        var volumesAwaitingDecision = (attentionByKind ?? throw new InvalidOperationException("The alerts that need attention could not be counted."))
            .GetValueOrDefault("workload.volumes_awaiting_decision");
        var missingClaims = details.Sum(detail => detail.Volumes.Count(volume => volume.ResizeState == Reeve.Workloads.Abstractions.Contracts.WorkloadVolumeResizeState.Missing));
        var state = SystemStatusDecisions.WorkloadsState(attention.Length, volumesAwaitingDecision, missingClaims);
        var fact = SystemStatusDecisions.WorkloadsFact(instances.Count, attention.Length, volumesAwaitingDecision, missingClaims, volumeCount);
        return new SystemStatusBox("workloads", state, fact,
            new SystemWorkloadsDetail(instances.Select(instance =>
            {
                var identity = SystemStatusDecisions.WorkloadIdentity(instance.Id, instance.GroupInstanceId, instance.WorkloadId, names);
                return new SystemWorkloadState(instance.Id, instance.State.ToString(), SystemStatusDecisions.WorkloadNeedsAttention(instance.State.ToString()),
                    identity.PluginInstanceId, identity.WorkloadId, identity.DisplayName, instance.StateMessage);
            }).ToArray(), details, volumesAwaitingDecision));
    }

    private async Task<IReadOnlyDictionary<Guid, string>> ReadPluginNamesAsync(
        IReadOnlyCollection<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance> instances, CancellationToken cancellationToken)
    {
        var ownerIds = instances.Select(instance => instance.GroupInstanceId).Distinct().ToArray();
        var names = await db.PluginInstances.AsNoTracking().Where(plugin => ownerIds.Contains(plugin.Id))
            .ToDictionaryAsync(plugin => plugin.Id, plugin => plugin.DisplayName, cancellationToken);
        foreach (var application in await db.WorkloadApplications.AsNoTracking()
                     .Where(application => ownerIds.Contains(application.Id))
                     .Select(application => new { application.Id, application.DisplayName })
                     .ToListAsync(cancellationToken))
        {
            names[application.Id] = application.DisplayName;
        }

        return names;
    }

    private async Task<SystemStatusBox> ReadGatewayStatusAsync(CancellationToken cancellationToken)
    {
        var live = await sessions.GetAllAsync(cancellationToken);
        var aggregate = await sessionDiagnostics.GetGatewayStatusAsync(cancellationToken);
        var liveDtos = live.Select(session => new WorkloadGatewaySessionDto
        {
            InstanceId = session.InstanceId,
            SessionId = session.SessionId,
            AppVersion = session.AppVersion,
            SpecHash = session.SpecHash,
            ConnectedAtUtc = session.ConnectedAtUtc,
            LastActivityUtc = session.LastActivityUtc,
        }).ToArray();
        var failures = aggregate.RecentHandshakeFailures.Select(failure => new WorkloadHandshakeFailureDto
        {
            InstanceId = failure.InstanceId,
            LastAttemptState = failure.LastAttemptState.ToString(),
            LastAttemptDetail = failure.LastAttemptDetail,
            LastAttemptAtUtc = failure.LastAttemptAtUtc,
            LastDisconnectCause = failure.LastDisconnectCause.ToString(),
            LastDisconnectAtUtc = failure.LastDisconnectAtUtc,
        }).ToArray();
        var instances = await workloadInstances.ListAllAsync(cancellationToken);
        var names = await ReadPluginNamesAsync(instances, cancellationToken);
        var response = new SystemGatewayDetail(liveDtos, liveDtos.Length, failures, aggregate.LastSeenConnectedCount, aggregate.TotalInstancesWithDiagnostics,
            [.. instances.Select(instance => SystemStatusDecisions.WorkloadIdentity(instance.Id, instance.GroupInstanceId, instance.WorkloadId, names))]);
        return new SystemStatusBox("gateway", failures.Length == 0 ? "Ok" : "Attention",
            $"{SystemStatusDecisions.Count(liveDtos.Length, "live session")} · {SystemStatusDecisions.Count(failures.Length, "recent handshake failure")}", response);
    }

    internal async Task<SystemStatusBox> ReadAlertBoxAsync(string id, AlertViewer viewer, IReadOnlyDictionary<string, int>? attentionByKind, CancellationToken cancellationToken)
    {
        var count = SystemStatusHostedAlerts.CountOf(id, attentionByKind ?? throw new InvalidOperationException("The alerts that need attention could not be counted."));
        if (count == 0) return new SystemStatusBox(id, "Ok", "No items need attention") { Alerts = [] };
        var page = await alerts.ListAsync(viewer, new AlertListQuery(BoxId: id, NeedsAttention: true, Limit: 10), cancellationToken);
        return new SystemStatusBox(id, "Attention", SystemStatusDecisions.AttentionPhrase(count)) { Alerts = AlertsOf(page.Items, viewer) };
    }

    private AlertDto[] AlertsOf(IReadOnlyList<AlertListItem> items, AlertViewer viewer) =>
        items.Select(item => AlertMapper.ToDto(item, viewer, plugins)).ToArray();

    private async Task<SystemStatusBox> ReadDevicesBoxAsync(AlertViewer viewer, IReadOnlyDictionary<string, int>? attentionByKind, CancellationToken cancellationToken)
    {
        var fleet = await ReadEnabledPluginHealthAsync(cancellationToken);
        var lost = fleet.Health.Where(pair => pair.Value.SessionLost).Select(pair => pair.Key).ToHashSet();
        var attention = await deviceAttention.ReadAsync(viewer, fleet.Enabled, lost, cancellationToken);
        var count = attentionByKind is null ? 0 : SystemStatusHostedAlerts.CountOf(DevicesKey, attentionByKind);
        IReadOnlyList<AlertListItem> items = count == 0 ? Array.Empty<AlertListItem>()
            : (await alerts.ListAsync(viewer, new AlertListQuery(BoxId: DevicesKey, NeedsAttention: true, Limit: 10), cancellationToken)).Items;
        return new SystemStatusBox(DevicesKey, attention.SourceLost > 0 ? "Attention" : "Ok", SystemStatusDecisions.DevicesFact(attention))
        {
            Alerts = AlertsOf(items, viewer),
        };
    }

    private sealed record EnabledPluginHealth(IReadOnlySet<Guid> Enabled, IReadOnlyDictionary<Guid, ComposedPluginHealth> Health);

    private Task<EnabledPluginHealth> ReadEnabledPluginHealthAsync(CancellationToken cancellationToken) =>
        enabledPluginHealthTask ??= ReadEnabledPluginHealthCoreAsync(cancellationToken);

    private async Task<EnabledPluginHealth> ReadEnabledPluginHealthCoreAsync(CancellationToken cancellationToken)
    {
        var enabled = await db.PluginInstances.AsNoTracking().Where(instance => instance.IsEnabled).ToListAsync(cancellationToken);
        var visible = enabled.AsQueryable().OperatorVisible().ToList();
        return new EnabledPluginHealth(enabled.Select(instance => instance.Id).ToHashSet(), await pluginHealth.ReadAsync(visible, cancellationToken));
    }

    private async Task<AlertAttentionTally?> ReadAlertTallyAsync(AlertViewer viewer, CancellationToken cancellationToken)
    {
        try
        {
            var warningAndAbove = await alerts.ListAsync(viewer, new AlertListQuery(NeedsAttention: true, MinimumSeverity: Reeve.Domain.Entities.IssueSeverity.Warning, Limit: 1), cancellationToken);
            var errorAndAbove = await alerts.ListAsync(viewer, new AlertListQuery(NeedsAttention: true, MinimumSeverity: Reeve.Domain.Entities.IssueSeverity.Error, Limit: 1), cancellationToken);
            var critical = await alerts.ListAsync(viewer, new AlertListQuery(NeedsAttention: true, MinimumSeverity: Reeve.Domain.Entities.IssueSeverity.Critical, Limit: 1), cancellationToken);
            return new AlertAttentionTally(critical.AttentionCount, errorAndAbove.AttentionCount - critical.AttentionCount,
                warningAndAbove.AttentionCount - errorAndAbove.AttentionCount);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "System status could not read visible alerts.");
            return null;
        }
    }

    private async Task<IReadOnlyDictionary<string, AlertKindSeverities>?> ReadSeverityByKindAsync(AlertViewer viewer, CancellationToken cancellationToken)
    {
        try { return await alerts.WorstSeverityByKindAsync(viewer, cancellationToken); }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "System status could not read the severity of the alerts behind its boxes.");
            return null;
        }
    }

    private async Task<SystemStatusBox> ReadBoxSafelyAsync(
        string id,
        Func<Task<SystemStatusBox>> read,
        CancellationToken cancellationToken)
    {
        try { return await read(); }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "System status could not read the {BoxId} box.", id);
            return new SystemStatusBox(id, UnavailableValue, $"{id} status is unavailable");
        }
    }

    private SystemStatusBox ReadCertificates(IReadOnlySet<string> permissions)
    {
        if (!SystemStatusDecisions.IncludeHostCa(permissions) && !SystemStatusDecisions.IncludeProviderCa(permissions))
            return new SystemStatusBox(CertificatesKey, "Ok", "Certificate details are not shown to your account");
        var now = DateTimeOffset.UtcNow;
        var items = new List<SystemCertificateDto>();
        if (SystemStatusDecisions.IncludeHostCa(permissions))
            ReadCertificateSource(tlsOptions.Value.TrustedCaCertificates, "Tls:TrustedCaCertificates", now, items, providerBundle: false);
        if (SystemStatusDecisions.IncludeProviderCa(permissions))
            foreach (var provider in secretProviderOptions)
                ReadCertificateSource(provider.Value.CaBundle, $"SecretProviders__{provider.Key}__Parameters__CaBundle", now, items, providerBundle: true);
        var nextExpiry = items.OrderBy(item => item.NotAfterUtc).FirstOrDefault()?.NotAfterUtc.ToString("yyyy-MM-dd");
        var hasExpired = items.Any(item => !item.Valid || item.Expired);
        var hasExpiring = items.Any(item => !item.Expired && item.ExpiresWithin30Days);
        var visibleItems = SystemStatusDecisions.IncludeHostCa(permissions)
            ? items.ToArray()
            : items.Where(item => item.Source.StartsWith("SecretProviders__", StringComparison.Ordinal)).ToArray();
        return new SystemStatusBox(CertificatesKey, SystemStatusDecisions.CertificateState(hasExpired, hasExpiring),
            SystemStatusDecisions.Count(visibleItems.Length, "certificate") + (nextExpiry is null ? "" : $" · next expiry {nextExpiry}"),
            new SystemCertificatesDetail(visibleItems));
    }

    private static void ReadCertificateSource(string? value, string source, DateTimeOffset now, ICollection<SystemCertificateDto> items, bool providerBundle)
    {
        var certificates = string.IsNullOrWhiteSpace(value)
            ? new System.Security.Cryptography.X509Certificates.X509Certificate2Collection()
            : providerBundle
                ? VaultCertificateValidation.LoadBundleOrPath(value)
                : TlsOptions.LoadCertificates(value);
        foreach (var cert in certificates.Cast<System.Security.Cryptography.X509Certificates.X509Certificate2>())
            {
                var expires = new DateTimeOffset(cert.NotAfter.ToUniversalTime());
                var notBefore = new DateTimeOffset(cert.NotBefore.ToUniversalTime());
                items.Add(new SystemCertificateDto(source, cert.Subject, cert.Issuer, cert.Thumbprint,
                    notBefore, expires, notBefore <= now && expires > now, expires <= now, expires <= now.Add(ExpiryWarning)));
                cert.Dispose();
            }
    }

    private async Task<(string State, string Fact)> ReadVersionConsensusAsync(CancellationToken cancellationToken)
    {
        var split = await hostBuildConsensus.FindSplitAsync(cancellationToken);
        return split is null ? (SystemStatusDecisions.VersionState(false, false), $"{appVersion.InformationalVersion} on every replica")
            : (SystemStatusDecisions.VersionState(split.IsReadFault, true), SystemStatusDecisions.VersionFact(split, appVersion.InformationalVersion));
    }

    private async Task<ReplicaRoster> ReadRosterAsync(CancellationToken cancellationToken)
    {
        rosterTask ??= rosterReader.ReadAsync(cancellationToken);
        return await rosterTask;
    }

    private async Task<IActionResult> AuditReplicaRemovedAsync(string replicaId, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId)) return NoContent();
        await auditWriter.WriteAsync(new AuditEntry(userId, "system.replica.removed", "Replica", Metadata: new { ReplicaId = replicaId }), cancellationToken);
        return NoContent();
    }

    private sealed record ReplicaLogsRequest(string ReplicaId, int Count);
}
