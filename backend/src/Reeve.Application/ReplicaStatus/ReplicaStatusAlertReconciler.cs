using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Bootstrap;
using Reeve.Application.Configuration;
using Reeve.Application.Serialization;
using Reeve.Domain.Alerts;

namespace Reeve.Application.ReplicaStatus;

public sealed record ReplicaStatusReconcileResult(bool Skipped, int Raised, int Cleared);

public sealed partial class ReplicaStatusAlertReconciler(
    IReplicaRosterReader rosterReader,
    IPluginInstanceNames instanceNames,
    IAlertRegistry alerts,
    IOpenAlertReader openAlerts,
    IPoolAlertFacts poolFacts,
    ISystemClock clock,
    ILogger<ReplicaStatusAlertReconciler> logger)
{
    private const string LoadFault = "plugin.load_fault";
    private const string PoolNotConnected = "plugin.pool_not_connected";
    private const string ProviderUnhealthy = "secrets.provider_unhealthy";
    private const string ReferencesUnresolved = "secrets.references_unresolved";
    private const string SafeMode = "cluster.safe_mode";
    private const string StartRefused = "cluster.start_refused";
    private const string ConfigurationInvalid = "configuration.invalid";
    private const string ConfigurationPending = "configuration.pending";
    private const string ReplicaParameter = "replica";
    private const string ReasonParameter = "reason";
    private const string FeatureParameter = "feature";
    private const string ManagedConfigurationDocs = "docs/operations/managed-configuration.md";
    private const int ReasonLength = 300;
    private const int SingleReasonLength = 1000;
    private const int MessageLength = 1900;

    private static readonly string[] Kinds = [LoadFault, PoolNotConnected, ProviderUnhealthy, ReferencesUnresolved, SafeMode, StartRefused, ConfigurationInvalid, ConfigurationPending];

    private sealed record Desired(AlertKindDefinition Kind, AlertFingerprint Fingerprint, string Message, string MetadataJson, string? DocsUrl);

    private sealed record Evidence(
        IReadOnlyList<ReplicaStatusReport> Reports, IReadOnlyList<string> Silent, IReadOnlyList<ReplicaRefusal> Refusals,
        IReadOnlyList<AwayPool> AwayPools, IReadOnlySet<string> ConnectingPoolIds, IReadOnlySet<string> RequiredPoolIds)
    {
        public ReplicaStatusReport? LatestReferenceScan { get; } = Reports.Where(report => report.UnresolvedSecretReferences is not null)
            .OrderByDescending(report => report.UnresolvedSecretReferencesScannedAtUtc ?? DateTimeOffset.MinValue)
            .ThenByDescending(report => report.UnresolvedSecretReferences)
            .FirstOrDefault();

        public bool MayClear(OpenAlertRef alert) => alert.Kind == StartRefused || (Silent.Count == 0 && alert.Kind switch
        {
            LoadFault => Reports.All(report => report.PluginFaultsKnown),
            PoolNotConnected => Reports.All(report => report.PluginFaultsKnown && report.PoolsNotConnected is not null && report.PoolClientFaults is not null),
            ProviderUnhealthy => Reports.All(report => report.SecretProvidersKnown),
            ReferencesUnresolved => Reports.Count > 0 && Reports.All(report => report.UnresolvedSecretReferences is not null)
                && RaisedAt(alert) is { } raised
                && Reports.Any(report => report.UnresolvedSecretReferences == 0 && report.UnresolvedSecretReferencesScannedAtUtc > raised),
            SafeMode => true,
            ConfigurationInvalid => Reports.All(report => report.ManagedConfigurationErrors is not null),
            ConfigurationPending => alert.Parameters.ContainsKey(ReplicaParameter)
                && Reports.All(report => report.ManagedConfigurationAwaitingRestart is not null),
            _ => false,
        });
    }

    public async Task<ReplicaStatusReconcileResult> ReconcileAsync(CancellationToken cancellationToken)
    {
        var evidence = await ReadEvidenceAsync(cancellationToken).ConfigureAwait(false);
        if (evidence is null)
            return new ReplicaStatusReconcileResult(true, 0, 0);

        var open = await openAlerts.ListOpenAsync(Kinds, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var desired = await DeriveAsync(evidence, open, now, cancellationToken).ConfigureAwait(false);
        var raised = 0;
        var cleared = 0;

        foreach (var alert in desired.Values)
        {
            try
            {
                await alerts.RaiseAsync(new AlertRaiseRequest(alert.Fingerprint, alert.Kind.Severity!.Value,
                    new AlertPayload(alert.Message, null, null, alert.DocsUrl ?? alert.Kind.DocumentationPath, alert.MetadataJson), now),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                raised++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "The {Kind} alert {Fingerprint} was not raised; the next pass retries.", alert.Kind.Code, alert.Fingerprint.Hash);
            }
        }

        foreach (var stale in open.Where(item => !desired.ContainsKey(item.Fingerprint) && evidence.MayClear(item)))
        {
            try
            {
                if (await alerts.ClearAsync(stale.Fingerprint, now, cancellationToken: cancellationToken).ConfigureAwait(false))
                    cleared++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "The {Kind} alert {Fingerprint} was not cleared; the next pass retries.", stale.Kind, stale.Fingerprint);
            }
        }

        return new ReplicaStatusReconcileResult(false, raised, cleared);
    }

    private async Task<Evidence?> ReadEvidenceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var roster = await rosterReader.ReadAsync(cancellationToken).ConfigureAwait(false);
            var reportsClientFaults = roster.Reports.Values.Any(report => report.PoolClientFaults is { Count: > 0 });
            var facts = roster.Clustered || reportsClientFaults ? await poolFacts.ReadAsync(cancellationToken).ConfigureAwait(false) : null;
            return new Evidence(roster.Reports.Values.OrderBy(report => report.ReplicaId, StringComparer.Ordinal).ToList(), SilentReplicas(roster),
                roster.Refusals.Values.OrderBy(refusal => refusal.ReplicaId, StringComparer.Ordinal).ToList(),
                facts is null ? [] : ClusterPoolAbsence.Of(facts, roster, clock.UtcNow),
                facts is null || !roster.Clustered ? new HashSet<string>(StringComparer.Ordinal) : facts.ConnectingPools.Select(pool => pool.PoolId).ToHashSet(StringComparer.Ordinal),
                facts is null ? new HashSet<string>(StringComparer.Ordinal) : facts.ConnectingPools.Where(pool => pool.RequiredProcesses > 0).Select(pool => pool.PoolId).ToHashSet(StringComparer.Ordinal));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Replica status reconciliation skipped: the reports or the pools could not be read.");
            return null;
        }
    }

    private List<string> SilentReplicas(ReplicaRoster roster)
    {
        var silent = roster.Silent.ToList();
        if (silent.Count > 0 && logger.IsEnabled(LogLevel.Information))
        {
            var silentReplicas = string.Join(", ", silent);
            LogClearsHeld(logger, silentReplicas);
        }

        return silent;
    }

    private async Task<Dictionary<string, Desired>> DeriveAsync(Evidence evidence, IReadOnlyList<OpenAlertRef> open, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var reports = evidence.Reports;
        var desired = new Dictionary<string, Desired>(StringComparer.Ordinal);

        await AddLoadFaultsAsync(desired, reports, cancellationToken).ConfigureAwait(false);
        var everywhere = PoolsLostEverywhere(evidence, now);
        AddPoolsNotConnected(desired, evidence, everywhere);
        AddPoolClientFaults(desired, evidence, now, everywhere);
        AddUnhealthyProviders(desired, reports);
        AddUnresolvedReferences(desired, evidence, open, now);
        AddSafeMode(desired, reports);
        AddInvalidConfiguration(desired, reports);
        AddPendingConfiguration(desired, reports);
        AddRefusedStarts(desired, evidence);

        return desired;
    }

    private static void Add<T>(Dictionary<string, Desired> desired, string kindCode, Dictionary<string, string?> parameters, Func<AlertKindDefinition, string> message, T metadata, JsonTypeInfo<T> metadataType, string? docsUrl = null)
    {
        var kind = AlertKindCatalog.All[kindCode];
        var fingerprint = AlertFingerprint.Create(kind, parameters);
        var text = message(kind);
        desired[fingerprint.Hash] = new Desired(kind, fingerprint, text.Length > MessageLength ? text[..MessageLength] : text,
            JsonSerializer.Serialize(metadata, metadataType), docsUrl);
    }

    private async Task AddLoadFaultsAsync(Dictionary<string, Desired> desired, IReadOnlyList<ReplicaStatusReport> reports, CancellationToken cancellationToken)
    {
        var faults = reports.SelectMany(report => report.FaultedPlugins.Select(fault => (report.ReplicaId, Fault: fault)))
            .GroupBy(item => item.Fault.InstanceId).ToList();
        var existing = faults.Count == 0
            ? new Dictionary<Guid, string>()
            : (await instanceNames.ResolveAsync(faults.Select(group => group.Key).ToArray(), cancellationToken).ConfigureAwait(false))
                .ToDictionary(pair => pair.Key, pair => pair.Value);
        foreach (var group in faults.Where(group => existing.ContainsKey(group.Key)))
        {
            var replicas = group.Select(item => item.ReplicaId).Distinct(StringComparer.Ordinal).ToArray();
            var reason = Reasons(group.Select(item => item.Fault.Message));
            Add(desired, LoadFault, new() { ["pluginInstanceId"] = group.Key.ToString("D") },
                kind => AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
                {
                    ["instance"] = existing[group.Key],
                    ["replicas"] = string.Join(", ", replicas),
                    [ReasonParameter] = reason,
                }),
                new PluginFaultAlertMetadata(replicas, group.First().Fault.PluginTypeId), ApplicationJsonContext.Default.PluginFaultAlertMetadata);
        }
    }

    private static IEnumerable<(string ReplicaId, PoolNotConnectedStatus Pool)> NotConnectedReports(Evidence evidence) =>
        evidence.Reports.SelectMany(report => (report.PoolsNotConnected ?? []).Select(pool => (report.ReplicaId, Pool: pool)))
            .Where(item => !evidence.ConnectingPoolIds.Contains(item.Pool.PoolId));

    private static IEnumerable<(string ReplicaId, PoolClientFaultStatus Fault)> AgedClientFaults(Evidence evidence, DateTimeOffset now) =>
        evidence.Reports.SelectMany(report => (report.PoolClientFaults ?? [])
            .Where(fault => evidence.RequiredPoolIds.Contains(fault.PoolId) && now - fault.SinceUtc >= PoolClientFaultText.AlertAfter)
            .Select(fault => (report.ReplicaId, Fault: fault)));

    private static HashSet<string> PoolsLostEverywhere(Evidence evidence, DateTimeOffset now)
    {
        var serving = evidence.Reports.Where(report => !report.SafeMode).Select(report => report.ReplicaId).ToHashSet(StringComparer.Ordinal);
        var everywhere = evidence.AwayPools.Where(away => away.RequiredProcesses > 0).Select(away => away.PoolId).ToHashSet(StringComparer.Ordinal);
        var cut = NotConnectedReports(evidence).Select(item => (item.ReplicaId, item.Pool.PoolId))
            .Concat(AgedClientFaults(evidence, now).Select(item => (item.ReplicaId, item.Fault.PoolId)));
        foreach (var group in cut.GroupBy(item => item.PoolId, StringComparer.Ordinal))
        {
            if (serving.Count > 0 && serving.IsSubsetOf(group.Select(item => item.ReplicaId)))
                everywhere.Add(group.Key);
        }

        return everywhere;
    }

    private static void AddPoolsNotConnected(Dictionary<string, Desired> desired, Evidence evidence, IReadOnlySet<string> everywhere)
    {
        foreach (var group in NotConnectedReports(evidence).GroupBy(item => item.Pool.PoolId, StringComparer.Ordinal))
        {
            var replicas = group.Select(item => item.ReplicaId).Distinct(StringComparer.Ordinal).ToArray();
            var endedAt = group.Select(item => item.Pool.LastSessionEndedAtUtc).Max();
            Add(desired, PoolNotConnected, new() { ["poolId"] = group.Key },
                kind => AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
                {
                    ["pool"] = group.Key,
                    ["replicas"] = string.Join(", ", replicas),
                    ["since"] = endedAt is { } ended
                        ? $"it was last available until {ended:u}"
                        : "it has not been available since the backend started",
                    ["waiting"] = group.Max(item => item.Pool.WaitingInstances).ToString(System.Globalization.CultureInfo.InvariantCulture),
                }),
                new PoolAlertMetadata(replicas, group.Key, everywhere.Contains(group.Key)), ApplicationJsonContext.Default.PoolAlertMetadata);
        }

        foreach (var away in evidence.AwayPools.Where(pool => pool.RequiredProcesses > 0))
        {
            Add(desired, PoolNotConnected, new() { ["poolId"] = away.PoolId },
                kind => AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
                {
                    ["pool"] = away.PoolId,
                    ["replicas"] = "any replica",
                    ["since"] = ClusterPoolAbsence.NoHostText,
                    ["waiting"] = away.WaitingInstances.ToString(System.Globalization.CultureInfo.InvariantCulture),
                }),
                new PoolAlertMetadata([], away.PoolId, true), ApplicationJsonContext.Default.PoolAlertMetadata);
        }
    }

    private static void AddPoolClientFaults(Dictionary<string, Desired> desired, Evidence evidence, DateTimeOffset now, IReadOnlySet<string> everywhere)
    {
        foreach (var group in AgedClientFaults(evidence, now).GroupBy(item => item.Fault.PoolId, StringComparer.Ordinal))
        {
            var replicas = group.Select(item => item.ReplicaId).Distinct(StringComparer.Ordinal).ToArray();
            var text = string.Join(" ", group.SelectMany(item => PoolClientFaultText.Sentences(item.ReplicaId, item.Fault)).Distinct(StringComparer.Ordinal));
            Add(desired, PoolNotConnected, new() { ["poolId"] = group.Key }, _ => text,
                new PoolAlertMetadata(replicas, group.Key, everywhere.Contains(group.Key)), ApplicationJsonContext.Default.PoolAlertMetadata);
        }
    }

    private static void AddUnhealthyProviders(Dictionary<string, Desired> desired, IReadOnlyList<ReplicaStatusReport> reports)
    {
        foreach (var group in reports.SelectMany(report => report.SecretProviders.Where(p => p.IsUnhealthy).Select(p => (report.ReplicaId, Provider: p)))
                     .GroupBy(item => item.Provider.ProviderId, StringComparer.Ordinal))
        {
            var replicas = group.Select(item => item.ReplicaId).Distinct(StringComparer.Ordinal).ToArray();
            var reason = Reasons(group.Select(item => item.Provider.Reason ?? "health check failed"));
            Add(desired, ProviderUnhealthy, new() { ["providerId"] = group.Key },
                kind => AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
                {
                    ["id"] = group.Key,
                    ["replicas"] = string.Join(", ", replicas),
                    [ReasonParameter] = reason,
                }),
                new ReplicasAlertMetadata(replicas), ApplicationJsonContext.Default.ReplicasAlertMetadata);
        }
    }

    private static void AddUnresolvedReferences(Dictionary<string, Desired> desired, Evidence evidence, IReadOnlyList<OpenAlertRef> open, DateTimeOffset now)
    {
        if (evidence.LatestReferenceScan is { UnresolvedSecretReferences: > 0 } scan)
        {
            var fingerprint = AlertFingerprint.Create(AlertKindCatalog.All[ReferencesUnresolved], new Dictionary<string, string?>());
            var raisedAt = open.Where(item => item.Fingerprint == fingerprint.Hash).Select(RaisedAt).FirstOrDefault() ?? now;
            Add(desired, ReferencesUnresolved, [],
                kind => AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
                {
                    ["n"] = scan.UnresolvedSecretReferences.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                }),
                new RaisedAlertMetadata([scan.ReplicaId], raisedAt), ApplicationJsonContext.Default.RaisedAlertMetadata);
        }
    }

    private static void AddSafeMode(Dictionary<string, Desired> desired, IReadOnlyList<ReplicaStatusReport> reports)
    {
        foreach (var report in reports.Where(report => report.SafeMode))
        {
            Add(desired, SafeMode, new() { [ReplicaParameter] = report.ReplicaId },
                kind => AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
                {
                    [ReplicaParameter] = report.ReplicaId,
                    [ReasonParameter] = Reasons([report.SafeModeReason ?? "no reason recorded"], SingleReasonLength),
                }),
                new ReplicasAlertMetadata([report.ReplicaId]), ApplicationJsonContext.Default.ReplicasAlertMetadata);
        }
    }

    private static void AddInvalidConfiguration(Dictionary<string, Desired> desired, IReadOnlyList<ReplicaStatusReport> reports)
    {
        foreach (var report in reports)
        {
            foreach (var error in report.ManagedConfigurationErrors ?? [])
            {
                Add(desired, ConfigurationInvalid, new() { [FeatureParameter] = error.Feature, [ReplicaParameter] = report.ReplicaId },
                    kind => AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
                    {
                        [FeatureParameter] = error.Feature,
                        [ReplicaParameter] = report.ReplicaId,
                        [ReasonParameter] = Reasons([error.Reason], SingleReasonLength),
                    })
                        + (ManagedConfigurationError.KeepsLastValid(error.Feature) ? " " + ManagedConfigurationError.LastValidStaysInForce : string.Empty),
                    new ReplicasAlertMetadata([report.ReplicaId]), ApplicationJsonContext.Default.ReplicasAlertMetadata);
            }
        }
    }

    private static void AddPendingConfiguration(Dictionary<string, Desired> desired, IReadOnlyList<ReplicaStatusReport> reports)
    {
        foreach (var report in reports)
        {
            foreach (var waiting in report.ManagedConfigurationAwaitingRestart ?? [])
            {
                Add(desired, ConfigurationPending, new() { [FeatureParameter] = waiting.Feature, [ReplicaParameter] = report.ReplicaId },
                    kind => AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
                    {
                        [FeatureParameter] = waiting.Feature,
                        [ReasonParameter] = $"on replica {report.ReplicaId}, {Reasons([waiting.Reason], SingleReasonLength)}",
                    }),
                    new ReplicasAlertMetadata([report.ReplicaId]), ApplicationJsonContext.Default.ReplicasAlertMetadata, ManagedConfigurationDocs);
            }
        }
    }

    private static void AddRefusedStarts(Dictionary<string, Desired> desired, Evidence evidence)
    {
        foreach (var refusal in evidence.Refusals.Where(refusal => refusal.Recent))
        {
            Add(desired, StartRefused, new() { [ReplicaParameter] = refusal.ReplicaId },
                kind => AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
                {
                    [ReplicaParameter] = refusal.ReplicaId,
                    [ReasonParameter] = Reasons([refusal.Reason], SingleReasonLength),
                }),
                new RefusedAlertMetadata([refusal.ReplicaId], refusal.AtUtc), ApplicationJsonContext.Default.RefusedAlertMetadata);
        }
    }

    private static DateTimeOffset? RaisedAt(OpenAlertRef alert)
    {
        if (alert.MetadataJson is null)
            return null;
        try
        {
            using var document = JsonDocument.Parse(alert.MetadataJson);
            return document.RootElement.TryGetProperty("raisedAtUtc", out var value) && value.TryGetDateTimeOffset(out var at) ? at : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Reasons(IEnumerable<string> reasons, int length = ReasonLength) => string.Join("; ", reasons
        .Select(reason => reason.Trim().TrimEnd('.', ' '))
        .Select(reason => reason.Length > length ? reason[..length] : reason)
        .Where(reason => reason.Length > 0)
        .Distinct(StringComparer.Ordinal)
        .DefaultIfEmpty("no reason recorded"));

    [LoggerMessage(Level = LogLevel.Information, Message = "Replica status reconciliation holds its clears: no report yet from {Replicas}.")]
    private static partial void LogClearsHeld(ILogger logger, string replicas);
}
