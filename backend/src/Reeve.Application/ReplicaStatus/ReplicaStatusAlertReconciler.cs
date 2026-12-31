using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Serialization;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;

namespace Reeve.Application.ReplicaStatus;

public sealed record ReplicaStatusReconcileResult(bool Skipped, int Raised, int Cleared);

public sealed partial class ReplicaStatusAlertReconciler(
    IFleetReports fleetReports,
    IPluginInstanceNames instanceNames,
    IAlertRegistry alerts,
    IConfigView<OpenAlertState> openAlerts,
    IPoolAlertFacts poolFacts,
    ISystemClock clock,
    ILogger<ReplicaStatusAlertReconciler> logger)
{
    private const string LoadFault = "plugin.load_fault";
    private const string PoolNotConnected = "plugin.pool_not_connected";
    private const string PoolDegraded = "plugin.pool_degraded";
    private const string PoolParameter = "poolId";
    private const string ProviderUnhealthy = "secrets.provider_unhealthy";
    private const string ReferencesUnresolved = "secrets.references_unresolved";
    private const string ConfigurationInvalid = "configuration.invalid";
    private const string ConfigurationPending = "configuration.pending";
    private const string ConfigurationNotLoaded = "configuration.not_loaded";
    private const string GroupParameter = "group";
    private const string ReplicaParameter = "replica";
    private const string ReplicasParameter = "replicas";
    private const string ReasonParameter = "reason";
    private const string FeatureParameter = "feature";
    private const string ManagedConfigurationDocs = "docs/operations/managed-configuration.md";
    private const int ReasonLength = 300;
    private const int SingleReasonLength = 1000;
    private const int MessageLength = 1900;

    private static readonly string[] Kinds = [LoadFault, PoolNotConnected, PoolDegraded, ProviderUnhealthy, ReferencesUnresolved, ConfigurationInvalid, ConfigurationPending, ConfigurationNotLoaded];

    private IReadOnlyDictionary<string, PoolReplicaWatch> watches = new Dictionary<string, PoolReplicaWatch>(StringComparer.Ordinal);

    private sealed record Desired(AlertKindDefinition Kind, AlertFingerprint Fingerprint, IssueSeverity Severity, string Message, string MetadataJson, string? DocsUrl);

    private sealed record Evidence(
        IReadOnlyList<ReplicaStatusReport> Reports, IReadOnlyList<string> Silent,
        IReadOnlySet<string> RequiredPoolIds, IReadOnlySet<string> StoppedPoolIds, IReadOnlyDictionary<string, PoolReplicaWatch> Watches,
        IReadOnlyDictionary<string, string> StartingTexts)
    {
        public ReplicaStatusReport? LatestReferenceScan { get; } = Reports.Where(report => report.UnresolvedSecretReferences is not null)
            .OrderByDescending(report => report.UnresolvedSecretReferencesScannedAtUtc ?? DateTimeOffset.MinValue)
            .ThenByDescending(report => report.UnresolvedSecretReferences)
            .FirstOrDefault();

        public bool MayClear(OpenAlertRef alert) => alert.Kind switch
        {
            PoolDegraded => PoolIsFullOrNoLongerJudged(alert),
            _ => Silent.Count == 0 && MayClearWithEveryReplicaHeard(alert),
        };

        private bool PoolIsFullOrNoLongerJudged(OpenAlertRef alert) =>
            !alert.Parameters.TryGetValue(PoolParameter, out var poolId) || poolId is null
            || !Watches.TryGetValue(poolId, out var watch) || watch is PoolReplicaWatch.Full;

        private bool MayClearWithEveryReplicaHeard(OpenAlertRef alert) => alert.Kind switch
        {
            LoadFault => Reports.All(report => report.PluginFaultsKnown),
            PoolNotConnected => Reports.All(report => report.PoolClientFaults is not null),
            ProviderUnhealthy => Reports.All(report => report.SecretProvidersKnown),
            ReferencesUnresolved => Reports.Count > 0 && Reports.All(report => report.UnresolvedSecretReferences is not null)
                && RaisedAt(alert) is { } raised
                && Reports.Any(report => report.UnresolvedSecretReferences == 0 && report.UnresolvedSecretReferencesScannedAtUtc > raised),
            ConfigurationInvalid => Reports.All(report => report.ManagedConfigurationErrors is not null),
            ConfigurationPending => alert.Parameters.ContainsKey(ReplicaParameter)
                && Reports.All(report => report.ManagedConfigurationAwaitingRestart is not null),
            _ => false,
        };
    }

    public void ResetOwnership() => watches = new Dictionary<string, PoolReplicaWatch>(StringComparer.Ordinal);

    public async Task<ReplicaStatusReconcileResult> ReconcileAsync(CancellationToken cancellationToken)
    {
        if (openAlerts.TryGet() is null)
            return new ReplicaStatusReconcileResult(true, 0, 0);

        var fleet = await ReadFleetAsync(cancellationToken).ConfigureAwait(false);
        if (fleet is null)
            return new ReplicaStatusReconcileResult(true, 0, 0);

        var open = openAlerts.Current.Open(Kinds);
        var groups = await ApplyAsync(GroupsNotLoaded(fleet), open.Where(item => item.Kind == ConfigurationNotLoaded),
            item => MayClearGroup(fleet, item), clock.UtcNow, cancellationToken).ConfigureAwait(false);

        var evidence = await ReadEvidenceAsync(fleet, cancellationToken).ConfigureAwait(false);
        if (evidence is null)
            return groups with { Skipped = true };

        var now = clock.UtcNow;
        var desired = await DeriveAsync(evidence, open, now, cancellationToken).ConfigureAwait(false);
        var others = await ApplyAsync(desired, open.Where(item => item.Kind != ConfigurationNotLoaded),
            evidence.MayClear, now, cancellationToken).ConfigureAwait(false);

        return new ReplicaStatusReconcileResult(false, groups.Raised + others.Raised, groups.Cleared + others.Cleared);
    }

    private async Task<ReplicaStatusReconcileResult> ApplyAsync(Dictionary<string, Desired> desired, IEnumerable<OpenAlertRef> open,
        Func<OpenAlertRef, bool> mayClear, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var standing = open.ToList();
        var raised = 0;
        var cleared = 0;

        foreach (var alert in desired.Values)
        {
            if (standing.Any(item => item.Fingerprint == alert.Fingerprint.Hash && item.Says(alert.Message, alert.MetadataJson)))
                continue;

            try
            {
                await alerts.RaiseAsync(new AlertRaiseRequest(alert.Fingerprint, alert.Severity,
                    new AlertPayload(alert.Message, null, null, alert.DocsUrl ?? alert.Kind.DocumentationPath, alert.MetadataJson), now),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                raised++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "The {Kind} alert {Fingerprint} was not raised; the next pass retries.", alert.Kind.Code, alert.Fingerprint.Hash);
            }
        }

        foreach (var stale in standing.Where(item => !desired.ContainsKey(item.Fingerprint) && mayClear(item)))
        {
            if (await ClearAsync(stale, now, cancellationToken).ConfigureAwait(false))
                cleared++;
        }

        return new ReplicaStatusReconcileResult(false, raised, cleared);
    }

    private async Task<Fleet?> ReadFleetAsync(CancellationToken cancellationToken)
    {
        try
        {
            var fleet = await fleetReports.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (fleet.Silent.Count > 0)
                LogClearsHeld(logger, fleet.Silent);
            return fleet;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Replica status reconciliation skipped: the reports could not be read.");
            return null;
        }
    }

    private async Task<bool> ClearAsync(OpenAlertRef stale, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            return await alerts.ClearAsync(stale.Fingerprint, now, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The {Kind} alert {Fingerprint} was not cleared; the next pass retries.", stale.Kind, stale.Fingerprint);
            return false;
        }
    }

    private async Task<Evidence?> ReadEvidenceAsync(Fleet fleet, CancellationToken cancellationToken)
    {
        try
        {
            var facts = await poolFacts.ReadAsync(cancellationToken).ConfigureAwait(false);
            var required = facts.ConnectingPools.Where(pool => pool.RequiredProcesses > 0).ToList();
            var now = clock.UtcNow;
            watches = required.Where(pool => !pool.Stopped).ToDictionary(pool => pool.PoolId,
                pool => PoolReplicaWatch.Of(pool.Silos ?? throw new InvalidOperationException($"The pool {pool.PoolId} needs a process and has no silo reading."), pool.Replicas, watches.GetValueOrDefault(pool.PoolId) ?? new PoolReplicaWatch.Unobserved(), now),
                StringComparer.Ordinal);
            return new Evidence(Heard(fleet), fleet.Silent,
                required.Select(pool => pool.PoolId).ToHashSet(StringComparer.Ordinal),
                required.Where(pool => pool.Stopped).Select(pool => pool.PoolId).ToHashSet(StringComparer.Ordinal), watches,
                required.Where(pool => !pool.Stopped && pool.StartingInstances.Count > 0).ToDictionary(
                    pool => pool.PoolId, pool => $" Last seen starting there: {string.Join(", ", pool.StartingInstances)}.", StringComparer.Ordinal));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Replica status reconciliation of everything but the configuration groups skipped: the pools could not be read.");
            return null;
        }
    }

    private async Task<Dictionary<string, Desired>> DeriveAsync(Evidence evidence, IReadOnlyList<OpenAlertRef> open, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var reports = evidence.Reports;
        var desired = new Dictionary<string, Desired>(StringComparer.Ordinal);

        await AddLoadFaultsAsync(desired, reports, cancellationToken).ConfigureAwait(false);
        var everywhere = PoolsLostEverywhere(evidence, now);
        AddPoolClientFaults(desired, evidence, now, everywhere);
        AddDegradedPools(desired, evidence);
        AddUnhealthyProviders(desired, reports);
        AddUnresolvedReferences(desired, evidence, open, now);
        AddInvalidConfiguration(desired, reports);
        AddPendingConfiguration(desired, reports);

        return desired;
    }

    private static void Add<T>(Dictionary<string, Desired> desired, string kindCode, Dictionary<string, string?> parameters, Func<AlertKindDefinition, string> message, T metadata, JsonTypeInfo<T> metadataType, string? docsUrl = null, IssueSeverity? severity = null)
    {
        var kind = AlertKindCatalog.All[kindCode];
        var fingerprint = AlertFingerprint.Create(kind, parameters);
        var text = message(kind);
        desired[fingerprint.Hash] = new Desired(kind, fingerprint, severity ?? kind.Severity!.Value, text.Length > MessageLength ? text[..MessageLength] : text,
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
                    [ReplicasParameter] = string.Join(", ", replicas),
                    [ReasonParameter] = reason,
                }),
                new PluginFaultAlertMetadata(replicas, group.First().Fault.PluginTypeId), ApplicationJsonContext.Default.PluginFaultAlertMetadata);
        }
    }

    private static IEnumerable<(string ReplicaId, PoolClientFaultStatus Fault)> AgedClientFaults(Evidence evidence, DateTimeOffset now) =>
        evidence.Reports.SelectMany(report => (report.PoolClientFaults ?? [])
            .Where(fault => evidence.RequiredPoolIds.Contains(fault.PoolId) && now - fault.SinceUtc >= PoolClientFaultText.AlertAfter)
            .Select(fault => (report.ReplicaId, Fault: fault)));

    private static HashSet<string> PoolsLostEverywhere(Evidence evidence, DateTimeOffset now)
    {
        var reporting = evidence.Reports.Select(report => report.ReplicaId).ToHashSet(StringComparer.Ordinal);
        var everywhere = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in AgedClientFaults(evidence, now).Where(item => item.Fault.Reach() == PoolClientReach.NotConnected).GroupBy(item => item.Fault.PoolId, StringComparer.Ordinal))
        {
            if (reporting.IsSubsetOf(group.Select(item => item.ReplicaId)))
                everywhere.Add(group.Key);
        }

        return everywhere;
    }

    private static void AddPoolClientFaults(Dictionary<string, Desired> desired, Evidence evidence, DateTimeOffset now, IReadOnlySet<string> everywhere)
    {
        foreach (var group in AgedClientFaults(evidence, now).GroupBy(item => item.Fault.PoolId, StringComparer.Ordinal))
        {
            var replicas = group.Select(item => item.ReplicaId).Distinct(StringComparer.Ordinal).ToArray();
            var text = evidence.StoppedPoolIds.Contains(group.Key)
                ? $"The pool '{group.Key}' is stopped, so its plugins do not run and their devices do not answer. Start it in Extensions > Plugins > Pools."
                : string.Join(" ", group.SelectMany(item => PoolClientFaultText.Sentences(item.ReplicaId, item.Fault)).Distinct(StringComparer.Ordinal));
            Add(desired, PoolNotConnected, new() { ["poolId"] = group.Key },
                kind => AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string> { [ReasonParameter] = text }) + evidence.StartingTexts.GetValueOrDefault(group.Key),
                new PoolAlertMetadata(replicas, group.Key, everywhere.Contains(group.Key)), ApplicationJsonContext.Default.PoolAlertMetadata);
        }
    }

    private static void AddDegradedPools(Dictionary<string, Desired> desired, Evidence evidence)
    {
        foreach (var (poolId, watch) in evidence.Watches)
        {
            if (watch is PoolReplicaWatch.Degraded degraded)
            {
                Add(desired, PoolDegraded, new() { [PoolParameter] = poolId },
                    kind => AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
                    {
                        ["pool"] = poolId,
                        ["active"] = degraded.Active.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        [ReplicasParameter] = degraded.Replicas.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    }) + evidence.StartingTexts.GetValueOrDefault(poolId),
                    new PoolDegradedAlertMetadata(poolId, degraded.Active, degraded.Replicas, degraded.Since), ApplicationJsonContext.Default.PoolDegradedAlertMetadata);
            }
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
                    [ReplicasParameter] = string.Join(", ", replicas),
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

    private static List<ReplicaStatusReport> Heard(Fleet fleet) =>
        fleet.Replicas.Select(replica => replica.Report).OfType<ReplicaStatusReport>().ToList();

    private static bool MayClearGroup(Fleet fleet, OpenAlertRef alert) =>
        fleet.Silent.Count == 0 && alert.Parameters.TryGetValue(GroupParameter, out var group)
        && Heard(fleet).All(report => report.FailingConfigurationGroups is not null && report.UndecidedConfigurationGroups?.Contains(group) != true);

    private static Dictionary<string, Desired> GroupsNotLoaded(Fleet fleet)
    {
        var desired = new Dictionary<string, Desired>(StringComparer.Ordinal);
        foreach (var group in Heard(fleet).SelectMany(report => (report.FailingConfigurationGroups ?? []).Select(name => (report.ReplicaId, Name: name)))
                     .GroupBy(item => item.Name, StringComparer.Ordinal))
        {
            var replicas = group.Select(item => item.ReplicaId).ToArray();
            Add(desired, ConfigurationNotLoaded, new() { [GroupParameter] = group.Key },
                kind => AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
                {
                    [GroupParameter] = group.Key,
                    [ReplicasParameter] = string.Join(", ", replicas),
                }),
                new ReplicasAlertMetadata(replicas), ApplicationJsonContext.Default.ReplicasAlertMetadata,
                severity: group.Key is nameof(ConfigGroup.Access) or nameof(ConfigGroup.Plugins) ? IssueSeverity.Critical : IssueSeverity.Warning);
        }

        return desired;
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Replica status reconciliation holds its clears: no answer from {Replicas}.")]
    private static partial void LogClearsHeld(ILogger logger, IReadOnlyList<string> replicas);
}
