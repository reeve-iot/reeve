namespace Reeve.Api.Controllers;

using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using IssueSeverity = Reeve.Domain.Entities.IssueSeverity;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

internal static class SystemStatusDecisions
{
    private const string AttentionValue = "Attention";

    public static string ClusterState(int safeModeReplicas, int failingBoots, int attentionAlerts, int recentRefusals) =>
        safeModeReplicas > 0 || failingBoots > 0 || attentionAlerts > 0 || recentRefusals > 0 ? AttentionValue : "Ok";

    public static string ReportBoxState(bool redisReadable, int missingReports, int unhealthyItems) =>
        !redisReadable ? "Unavailable" : unhealthyItems > 0 ? AttentionValue : "Ok";

    public static string CertificateState(bool invalid, bool expiresWithin30Days) =>
        invalid ? AttentionValue : expiresWithin30Days ? "Information" : "Ok";

    public static string KeyRingState(int keysUsingOlderKek) => keysUsingOlderKek > 0 ? "Information" : "Ok";

    public static bool IncludeHostCa(IReadOnlySet<string> permissions) => permissions.Contains(PermissionCodes.IntegrationsManage);

    public static bool IncludeProviderCa(IReadOnlySet<string> permissions) => permissions.Contains(PermissionCodes.SecretsBind);

    public static string VersionState(bool readFault, bool split) =>
        readFault ? "Unavailable" : split ? AttentionValue : "Ok";

    public static string VersionFact(HostBuildSplit split, string thisReplicaVersion)
    {
        if (split.IsReadFault || split.Builds is not { Count: > 1 } builds) return split.Description;
        var versions = string.Join(", ", builds
            .OrderByDescending(build => build.Replicas).ThenBy(build => build.Version, StringComparer.Ordinal)
            .Select(build => $"{build.Version ?? "an unrecorded version"} on {ReplicaCount(build.Replicas)}"));
        return $"Replicas are running different Reeve versions ({versions}); the replica answering runs {thisReplicaVersion}. Restart any replica still on an older version, or finish the update.";
    }

    public const string AlertStatusUnavailable = "Alert status is unavailable";

    public static IReadOnlyList<string> AlertListBoxes { get; } = ["automations", "devices", "egress"];

    public static IReadOnlyList<string> AlertOnlyBoxes { get; } = ["automations", "egress"];

    public static string DevicesFact(Reeve.Infrastructure.Devices.DevicesAttention attention)
    {
        var fact = attention.SourceLost == 0 ? "No devices unreachable"
            : $"{attention.SourceLost} of {Count(attention.Devices, "device")} unreachable: their plugin or its session is down";
        return attention.ReportedOffline == 0 ? fact : $"{fact} · {Count(attention.ReportedOffline, "device")} offline by their own report";
    }

    public static IReadOnlySet<string> OwnFactBoxes(IEnumerable<SystemStatusBox> built, IReadOnlyCollection<string> alertListBoxes) =>
        built.Where(box => box.State == AttentionValue && !alertListBoxes.Contains(box.Id)).Select(box => box.Id).ToHashSet(StringComparer.Ordinal);

    public static bool NeedsSeverities(IEnumerable<SystemStatusBox> boxes, IReadOnlySet<string> ownFactBoxes) =>
        boxes.Any(box => box.State == AttentionValue && ownFactBoxes.Contains(box.Id) && StatusBoxCatalog.KindsOf(box.Id).Count > 0);

    public static IReadOnlyList<IssueSeverity> OwnFactSeverities(IEnumerable<SystemStatusBox> boxes, IReadOnlySet<string> ownFactBoxes,
        IReadOnlyDictionary<string, int>? attentionByKind, IReadOnlyDictionary<string, AlertKindSeverities>? severityByKind)
    {
        var hosted = attentionByKind ?? new Dictionary<string, int>(StringComparer.Ordinal);
        var counted = new List<IssueSeverity>();
        foreach (var box in boxes.Where(box => box.State == AttentionValue && ownFactBoxes.Contains(box.Id)))
        {
            if (severityByKind is null)
            {
                if (SystemStatusHostedAlerts.CountOf(box.Id, hosted) == 0) counted.Add(IssueSeverity.Warning);
                continue;
            }
            var filed = StatusBoxCatalog.KindsOf(box.Id).Where(kind => severityByKind.ContainsKey(kind.Code))
                .Select(kind => severityByKind[kind.Code]).ToArray();
            var own = OwnFactSeverity(filed.Length == 0 ? null : filed.Max(severities => severities.WorstOpen));
            var needing = filed.Max(severities => severities.WorstNeedingAttention);
            if (needing is null || own > needing) counted.Add(own);
        }
        return counted;
    }

    public static IssueSeverity OwnFactSeverity(IssueSeverity? worstOpenAlert) =>
        worstOpenAlert is { } severity && severity > IssueSeverity.Warning ? severity : IssueSeverity.Warning;

    public static string StatusLine(AlertAttentionTally? alerts, IReadOnlyCollection<IssueSeverity> ownFacts)
    {
        if (alerts is null) return AlertStatusUnavailable;
        var critical = alerts.Critical + ownFacts.Count(severity => severity == IssueSeverity.Critical);
        var errors = alerts.Errors + ownFacts.Count(severity => severity == IssueSeverity.Error);
        var warnings = alerts.Warnings + ownFacts.Count(severity => severity == IssueSeverity.Warning);
        var total = critical + errors + warnings;
        if (total == 0) return "All clear";
        var split = new List<string>();
        if (critical > 0) split.Add($"{critical} critical");
        if (errors > 0) split.Add(Count(errors, "error"));
        if (warnings > 0) split.Add(Count(warnings, "warning"));
        return $"{AttentionPhrase(total)}: {string.Join(", ", split)}";
    }

    public static string WithIncomplete(string statusLine, IEnumerable<string> silentReplicas, IEnumerable<SystemStatusBox> boxes)
    {
        var names = silentReplicas.Concat(boxes.Where(box => box.State == "Unavailable").Select(box => box.Id))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (names.Length == 0 && statusLine != AlertStatusUnavailable) return statusLine;
        return statusLine + " · status incomplete" + (names.Length == 0 ? "" : $": {string.Join(", ", names)}");
    }

    public static string Count(int count, string singular, string? plural = null) =>
        $"{count} {(count == 1 ? singular : plural ?? singular + "s")}";

    public static SystemPluginHealthIssue[] UnhealthyPlugins(IReadOnlyDictionary<Guid, ComposedPluginHealth> health, IReadOnlySet<Guid> listed) =>
        health.Where(pair => PluginHealthComposition.Rank(pair.Value.Status) >= PluginHealthComposition.Rank(PluginHealthStatus.NotConfigured) && !listed.Contains(pair.Key))
            .OrderBy(pair => pair.Key)
            .Select(pair => new SystemPluginHealthIssue(pair.Value.ReplicaId, pair.Key, pair.Value.Status.ToString(), pair.Value.Message, pair.Value.Cause.ToString()))
            .ToArray();

    public static (TFault[] Faults, SystemPluginHealthIssue[] Unhealthy) PluginLists<TFault>(
        IReadOnlyCollection<TFault> faults, IReadOnlyCollection<Guid> waiting, IReadOnlyDictionary<Guid, ComposedPluginHealth> health, Func<TFault, Guid> instanceOf)
    {
        var kept = faults.Where(fault => !(health.TryGetValue(instanceOf(fault), out var composed) && composed.Cause == PluginHealthCause.Pool)).ToArray();
        var listed = kept.Select(instanceOf).Concat(waiting).ToHashSet();
        return (kept, UnhealthyPlugins(health, listed));
    }

    public static string AttentionPhrase(int count) => count == 1 ? "1 item needs attention" : $"{count} items need attention";

    public static string ReplicaCount(int count) => Count(count, "replica");

    public static string WorkloadsState(int workloadsNeedingAttention, int volumesAwaitingDecision, int missingClaims) =>
        workloadsNeedingAttention > 0 || volumesAwaitingDecision > 0 || missingClaims > 0 ? AttentionValue : "Ok";

    public static string WorkloadsFact(int workloads, int workloadsNeedingAttention, int volumesAwaitingDecision, int missingClaims, int volumes) =>
        WorkloadsState(workloadsNeedingAttention, volumesAwaitingDecision, missingClaims) == "Ok"
            ? $"{Count(workloads, "workload")} · {Count(volumes, "volume")}"
            : string.Join(" · ", new[]
            {
                workloadsNeedingAttention > 0 ? (workloadsNeedingAttention == 1 ? "1 workload needs attention" : $"{workloadsNeedingAttention} workloads need attention") : null,
                volumesAwaitingDecision > 0 ? $"{Count(volumesAwaitingDecision, "volume")} awaiting a decision" : null,
                missingClaims > 0 ? $"{Count(missingClaims, "claim")} missing" : null,
                Count(volumes, "volume"),
            }.OfType<string>());

    public static bool WorkloadNeedsAttention(string state) => state is "Failed" or "Degraded" or "VersionSkew" or "Suspended";

    public static SystemWorkloadIdentity WorkloadIdentity(
        Guid workloadInstanceId, Guid pluginInstanceId, string workloadId, IReadOnlyDictionary<Guid, string> pluginNames) =>
        new(workloadInstanceId, pluginInstanceId, workloadId,
            pluginNames.TryGetValue(pluginInstanceId, out var name) && !string.IsNullOrWhiteSpace(name) ? name : workloadId);

    public static SystemWorkloadIdentity MatterBridgeIdentity { get; } = new(
        MatterBridgeWellKnownIds.MatterBridge, MatterBridgeWellKnownIds.MatterBridge,
        MatterBridgeWellKnownIds.AdapterType, MatterBridgeWellKnownIds.DisplayName);

    public static IReadOnlyList<SystemWorkloadIdentity> GatewayIdentities(IEnumerable<SystemWorkloadIdentity> workloads) =>
        [.. workloads, MatterBridgeIdentity];

    public static string DeliveryFact(int sinkCount, string severity, DateTimeOffset? lastFailureAtUtc)
    {
        var fact = sinkCount == 0 ? "Off" : $"{Count(sinkCount, "sink")}, from {severity}";
        return lastFailureAtUtc is { } failure
            ? $"{fact}; last failure {failure.UtcDateTime.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)} UTC"
            : fact;
    }
}

internal sealed record AlertAttentionTally(int Critical, int Errors, int Warnings);
