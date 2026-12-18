using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Repairs;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.PluginAbstractions.Alerts;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using PluginAbstractionsIssueSeverity = Reeve.PluginAbstractions.Repairs.IssueSeverity;
using PluginAbstractionsIssueReport = Reeve.PluginAbstractions.Repairs.IssueReport;
using PluginAbstractionsRegistry = Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry;

namespace Reeve.Infrastructure.Plugins.Repairs;

internal sealed class PluginIssueRegistry : PluginAbstractionsRegistry
{
    internal const int MaxMetadataBytes = 32 * 1024;
    internal const int MaxSubjectLength = 256;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid PluginInstanceId, string Code), IssueGate> Gates = new();

    internal static bool HasGate(Guid pluginInstanceId, string code) => Gates.ContainsKey((pluginInstanceId, code));

    internal static void ForgetInstance(Guid pluginInstanceId)
    {
        lock (Gates)
        {
            foreach (var entry in Gates)
            {
                if (entry.Key.PluginInstanceId != pluginInstanceId) continue;
                entry.Value.Forgotten = true;
                if (entry.Value.Users == 0) Gates.TryRemove(entry);
            }
        }
    }

    internal sealed class IssueGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users;
        public bool Forgotten;
    }

    internal static async Task<IssueGate> EnterGateAsync((Guid PluginInstanceId, string Code) key, CancellationToken cancellationToken)
    {
        IssueGate gate;
        lock (Gates)
        {
            gate = Gates.GetOrAdd(key, _ => new IssueGate());
            gate.Users++;
        }

        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            LeaveGate(key, gate);
            throw;
        }

        return gate;
    }

    internal static void ExitGate((Guid PluginInstanceId, string Code) key, IssueGate gate)
    {
        gate.Semaphore.Release();
        LeaveGate(key, gate);
    }

    private static void LeaveGate((Guid PluginInstanceId, string Code) key, IssueGate gate)
    {
        lock (Gates)
        {
            if (--gate.Users == 0 && gate.Forgotten) Gates.TryRemove(new KeyValuePair<(Guid, string), IssueGate>(key, gate));
        }
    }

    private readonly Guid pluginInstanceId;
    private readonly IServiceScopeFactory scopeFactory;
    private readonly ISystemClock clock;
    private readonly ILogger logger;
    private readonly ISystemAlertBus? alertBus;
    private readonly IAuditWriter? overrideAuditWriter;

    public PluginIssueRegistry(
        Guid pluginInstanceId,
        IServiceScopeFactory scopeFactory,
        ISystemClock clock,
        ILogger logger,
        IAuditWriter auditWriter,
        ISystemAlertBus? alertBus = null)
    {
        if (pluginInstanceId == Guid.Empty)
        {
            throw new ArgumentException("Plugin instance id is required.", nameof(pluginInstanceId));
        }
        this.pluginInstanceId = pluginInstanceId;
        this.scopeFactory = scopeFactory;
        this.clock = clock;
        this.logger = logger;
        this.alertBus = alertBus;
        this.overrideAuditWriter = auditWriter;
    }

    public PluginIssueRegistry(
        Guid pluginInstanceId,
        IServiceScopeFactory scopeFactory,
        ISystemClock clock,
        ILogger logger,
        ISystemAlertBus? alertBus = null)
    {
        if (pluginInstanceId == Guid.Empty)
        {
            throw new ArgumentException("Plugin instance id is required.", nameof(pluginInstanceId));
        }
        this.pluginInstanceId = pluginInstanceId;
        this.scopeFactory = scopeFactory;
        this.clock = clock;
        this.logger = logger;
        this.alertBus = alertBus;
        this.overrideAuditWriter = null;
    }

    public async Task RaiseIssueAsync(
        string code,
        PluginAbstractionsIssueSeverity severity,
        string message,
        string? fixHint = null,
        string? repairFlowId = null,
        IReadOnlyDictionary<string, object?>? metadata = null,
        CancellationToken cancellationToken = default)
        => await RaiseIssueCoreAsync(code, severity, message, fixHint, repairFlowId, metadata, null, null, cancellationToken);

    public Task RaiseIssueAsync(PluginAbstractionsIssueReport report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        var docsUrl = NormaliseDocsUrl(report.DocsUrl);
        return RaiseIssueCoreAsync(
            report.Code,
            report.Severity,
            report.Message,
            report.FixHint,
            report.RepairFlowId,
            report.Metadata,
            report.Subject,
            docsUrl,
            cancellationToken);
    }

    private static IReadOnlyDictionary<string, object?>? RollAwareMetadata(
        string trimmedCode, IReadOnlyDictionary<string, object?>? metadata)
    {
        var intentId = metadata is not null && metadata.TryGetValue("intentId", out var intentValue)
            ? Convert.ToString(intentValue, System.Globalization.CultureInfo.InvariantCulture)
            : null;
        if (PluginIssueAlerts.IsRollIncompleteCode(trimmedCode)
            && (!Guid.TryParse(intentId, out var parsedIntentId) || parsedIntentId == Guid.Empty))
        {
            throw new ArgumentException("A valid update intent id is required to raise a plugin roll alert.", nameof(metadata));
        }
        IReadOnlyDictionary<string, object?>? storedMetadata = metadata;
        if (PluginIssueAlerts.IsRollIncompleteCode(trimmedCode))
        {
            intentId = Guid.Parse(intentId!).ToString("D");
            storedMetadata = new Dictionary<string, object?>(metadata!, StringComparer.Ordinal) { ["intentId"] = intentId };
        }

        return storedMetadata;
    }

    private static bool IsHaltedRoll(string kindCode, IReadOnlyDictionary<string, object?>? metadata) =>
        string.Equals(kindCode, "plugin.roll_incomplete", StringComparison.Ordinal)
            && metadata is not null
            && ((metadata.TryGetValue("halted", out var halted) && halted is true)
                || (metadata.TryGetValue("haltId", out var haltId) && haltId is not null));

    private static bool CreatedOrChanged(AlertRecord? before, AlertRecord after) =>
        before is null
            || before.State != AlertState.Open
            || before.Severity != after.Severity
            || !string.Equals(before.Payload.Message, after.Payload.Message, StringComparison.Ordinal)
            || !string.Equals(before.Payload.FixHint, after.Payload.FixHint, StringComparison.Ordinal)
            || !string.Equals(before.Payload.DocsUrl, after.Payload.DocsUrl, StringComparison.Ordinal);

    private async Task RaiseIssueCoreAsync(
        string code,
        PluginAbstractionsIssueSeverity severity,
        string message,
        string? fixHint,
        string? repairFlowId,
        IReadOnlyDictionary<string, object?>? metadata,
        string? subject,
        string? docsUrl,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        var trimmedCode = NormaliseCode(code);
        var normalizedSubject = NormaliseSubject(subject);
        EnsureSubjectSupported(trimmedCode, normalizedSubject);
        var storedMetadata = RollAwareMetadata(trimmedCode, metadata);
        var fingerprint = PluginIssueAlerts.FingerprintOf(pluginInstanceId, trimmedCode, normalizedSubject);
        var kind = AlertKindCatalog.All[fingerprint.Kind];
        var haltedRoll = IsHaltedRoll(kind.Code, metadata);
        var domainSeverity = haltedRoll ? IssueSeverity.Error : kind.Severity ?? ToDomainSeverity(severity);
        var payload = new AlertPayload(
            NormaliseMessage(message),
            string.IsNullOrWhiteSpace(fixHint) ? null : fixHint,
            string.IsNullOrWhiteSpace(repairFlowId) ? null : repairFlowId,
            docsUrl,
            SerialiseMetadataOrNull(storedMetadata));
        var gateKey = (pluginInstanceId, trimmedCode);
        var gate = await EnterGateAsync(gateKey, cancellationToken);
        try
        {
            using var scope = scopeFactory.CreateScope();
            var lookup = scope.ServiceProvider.GetRequiredService<IAlertLookup>();
            var folded = await FoldedIntoOutageAsync(lookup, trimmedCode, cancellationToken);
            if (folded) domainSeverity = IssueSeverity.Info;

            var auditWriter = overrideAuditWriter ?? scope.ServiceProvider.GetRequiredService<IAuditWriter>();

            var before = await lookup.FindAsync(fingerprint.Hash, cancellationToken);
            var now = clock.UtcNow;
            await scope.ServiceProvider.GetRequiredService<IAlertRegistry>().RaiseAsync(
                new AlertRaiseRequest(fingerprint, domainSeverity, payload, now, PluginAuthored: true,
                    Continues: [.. PluginIssueAlerts.CodesFoldedInto(trimmedCode).Select(detail => PluginIssueAlerts.FingerprintOf(pluginInstanceId, detail).Hash)]),
                cancellationToken: cancellationToken);
            var after = await lookup.FindAsync(fingerprint.Hash, cancellationToken);
            if (after is null)
            {
                logger.LogWarning(
                    "PluginIssueRegistry.RaiseIssueAsync called for unknown plugin instance {PluginInstanceId}; ignoring.",
                    pluginInstanceId);
                return;
            }

            var createdOrChanged = CreatedOrChanged(before, after);
            if (!createdOrChanged) return;

            var auditPayload = new Dictionary<string, object?>
            {
                ["pluginInstanceId"] = pluginInstanceId,
                ["code"] = trimmedCode,
                ["severity"] = after.Severity.ToString(),
                ["initiatedBy"] = "system",
            };
            if (normalizedSubject is not null) auditPayload["subject"] = normalizedSubject;
            await auditWriter.WriteAsync(
                new AuditEntry(
                    null,
                    "repairs.issue.raised",
                    "PluginIssue",
                    after.Id,
                    auditPayload),
                cancellationToken);

            if (!folded && alertBus is not null)
            {
                var raised = new RepairsIssueRaisedEvent(
                    after.Id,
                    pluginInstanceId,
                    trimmedCode,
                    after.Severity.ToString(),
                    after.Payload.Message,
                    after.Payload.FixHint,
                    RepairOffers.Offered(pluginInstanceId, after.Payload.RepairFlowId, scope.ServiceProvider.GetRequiredService<IPluginInstanceManager>()),
                    now);
                await alertBus.PublishAsync(raised, cancellationToken);
            }
        }
        finally
        {
            ExitGate(gateKey, gate);
        }
    }

    private async Task<bool> FoldedIntoOutageAsync(IAlertLookup lookup, string code, CancellationToken cancellationToken)
    {
        if (PluginIssueAlerts.OutageCodeFolding(code) is not { } outageCode) return false;
        var outage = PluginIssueAlerts.FingerprintOf(pluginInstanceId, outageCode);
        return await OpenIssueAsync(lookup, outage.Hash, cancellationToken) is not null;
    }

    private static async Task<AlertRecord?> OpenIssueAsync(IAlertLookup lookup, string fingerprint, CancellationToken cancellationToken)
    {
        var row = await lookup.FindAsync(fingerprint, cancellationToken);
        return row is { State: AlertState.Open } ? row : null;
    }

    public Task ClearIssueAsync(string code, CancellationToken cancellationToken = default) =>
        ClearIssueAsync(code, null, cancellationToken);

    public async Task ClearIssueAsync(string code, string? subject, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        var trimmedCode = NormaliseCode(code);
        var normalizedSubject = NormaliseSubject(subject);
        EnsureSubjectSupported(trimmedCode, normalizedSubject);
        if (PluginIssueAlerts.IsRollIncompleteCode(trimmedCode))
        {
            await ClearRollIssuesAsync(trimmedCode, intentId: null, cancellationToken).ConfigureAwait(false);
            return;
        }

        var fingerprint = PluginIssueAlerts.FingerprintOf(pluginInstanceId, trimmedCode, normalizedSubject);
        var key = (pluginInstanceId, trimmedCode);
        if (!Gates.ContainsKey(key))
        {
            using var probe = scopeFactory.CreateScope();
            var probeLookup = probe.ServiceProvider.GetRequiredService<IAlertLookup>();
            if (await OpenIssueAsync(probeLookup, fingerprint.Hash, cancellationToken) is null) return;
        }

        var gate = await EnterGateAsync(key, cancellationToken);
        try
        {
            using var scope = scopeFactory.CreateScope();
            var auditWriter = overrideAuditWriter ?? scope.ServiceProvider.GetRequiredService<IAuditWriter>();
            var existing = await OpenIssueAsync(scope.ServiceProvider.GetRequiredService<IAlertLookup>(), fingerprint.Hash, cancellationToken);
            if (existing is null) return;
            await scope.ServiceProvider.GetRequiredService<IAlertRegistry>().ClearAsync(fingerprint.Hash, clock.UtcNow, cancellationToken: cancellationToken);
            var auditPayload = new Dictionary<string, object?>
            {
                ["pluginInstanceId"] = pluginInstanceId,
                ["code"] = trimmedCode,
                ["severity"] = existing.Severity.ToString(),
                ["initiatedBy"] = "system",
            };
            if (normalizedSubject is not null) auditPayload["subject"] = normalizedSubject;
            await auditWriter.WriteAsync(
                new AuditEntry(
                    null,
                    "repairs.issue.cleared",
                    "PluginIssue",
                    existing.Id,
                    auditPayload),
                cancellationToken);
        }
        finally
        {
            ExitGate(key, gate);
        }
    }

    internal Task ClearRollIssueAsync(string code, Guid intentId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        code = NormaliseCode(code);
        if (!PluginIssueAlerts.IsRollIncompleteCode(code)) throw new ArgumentException("A roll issue code is required.", nameof(code));
        if (intentId == Guid.Empty) throw new ArgumentException("An update intent is required.", nameof(intentId));
        return ClearRollIssuesAsync(code, intentId.ToString("D"), cancellationToken);
    }

    private async Task ClearRollIssuesAsync(string code, string? intentId, CancellationToken cancellationToken)
    {
        code = NormaliseCode(code);
        var workload = PluginIssueAlerts.WorkloadOfRollCode(code);
        if (workload is null) return;

        var key = (pluginInstanceId, code);
        if (!Gates.ContainsKey(key))
        {
            using var probe = scopeFactory.CreateScope();
            if ((await FindOpenRollAlertsAsync(probe, code, intentId, cancellationToken).ConfigureAwait(false)).Length == 0) return;
        }

        var gate = await EnterGateAsync(key, cancellationToken).ConfigureAwait(false);
        try
        {
            await ClearRollIssuesUnderGateAsync(code, intentId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ExitGate(key, gate);
        }
    }

    private async Task<OpenAlertRef[]> FindOpenRollAlertsAsync(IServiceScope scope, string code, string? intentId, CancellationToken cancellationToken)
    {
        var workload = PluginIssueAlerts.FingerprintOf(pluginInstanceId, code).Parameters["workload"];
        var open = await scope.ServiceProvider.GetRequiredService<IOpenAlertReader>()
            .ListOpenAsync(["plugin.roll_incomplete"], cancellationToken).ConfigureAwait(false);
        return open.Where(item => item.Parameters.TryGetValue("pluginInstanceId", out var instance)
                && string.Equals(instance, pluginInstanceId.ToString("D"), StringComparison.OrdinalIgnoreCase)
                && item.Parameters.TryGetValue("workload", out var currentWorkload)
                && string.Equals(currentWorkload, workload, StringComparison.Ordinal)
                && RollIntentMatches(item.MetadataJson, intentId))
            .ToArray();
    }

    private static bool RollIntentMatches(string? metadataJson, string? intentId)
    {
        if (intentId is null) return true;
        return Guid.TryParse(intentId, out var expectedIntentId)
            && RollAlertMetadata.Matches(metadataJson, expectedIntentId);
    }

    private async Task ClearRollIssuesUnderGateAsync(string code, string? intentId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var matches = await FindOpenRollAlertsAsync(scope, code, intentId, cancellationToken).ConfigureAwait(false);
        if (matches.Length == 0) return;

        var alerts = scope.ServiceProvider.GetRequiredService<IAlertRegistry>();
        var lookup = scope.ServiceProvider.GetRequiredService<IAlertLookup>();
        var auditWriter = overrideAuditWriter ?? scope.ServiceProvider.GetRequiredService<IAuditWriter>();
        foreach (var match in matches)
        {
            var existing = await lookup.FindAsync(match.Fingerprint, cancellationToken).ConfigureAwait(false);
            if (existing is null) continue;
            var cleared = intentId is null
                ? await alerts.ClearAsync(match.Fingerprint, clock.UtcNow, cancellationToken: cancellationToken).ConfigureAwait(false)
                : await alerts.ClearRollAsync(match.Fingerprint, Guid.Parse(intentId), clock.UtcNow, cancellationToken).ConfigureAwait(false);
            if (!cleared) continue;
            await auditWriter.WriteAsync(new AuditEntry(null, "repairs.issue.cleared", "PluginIssue", existing.Id,
                new { pluginInstanceId, code, severity = existing.Severity.ToString(), initiatedBy = "system" }), cancellationToken).ConfigureAwait(false);
        }
    }

    private string? SerialiseMetadataOrNull(IReadOnlyDictionary<string, object?>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return null;
        }
        string json;
        try
        {
            json = JsonSerializer.Serialize(metadata);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "PluginIssueRegistry: metadata serialisation failed for plugin instance {PluginInstanceId}; raising issue without metadata.",
                pluginInstanceId);
            return null;
        }
        var bytes = System.Text.Encoding.UTF8.GetByteCount(json);
        if (bytes > MaxMetadataBytes)
        {
            logger.LogWarning(
                "PluginIssueRegistry: metadata payload of {Bytes} bytes exceeds the {Cap} byte cap; raising issue without metadata.",
                bytes, MaxMetadataBytes);
            return null;
        }
        return json;
    }

    private static string NormaliseCode(string code)
    {
        var trimmed = code.Trim();
        return trimmed.Length > 128
            ? throw new ArgumentException("Issue code must be 128 characters or fewer.", nameof(code))
            : trimmed;
    }

    private static string NormaliseMessage(string message)
    {
        var trimmed = message.Trim();
        return trimmed.Length > 2000 ? trimmed[..2000] : trimmed;
    }

    private static string? NormaliseSubject(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject)) return null;
        var trimmed = subject.Trim();
        if (trimmed.Length > MaxSubjectLength)
            throw new ArgumentException($"Subject must be {MaxSubjectLength} characters or fewer.", nameof(subject));
        if (trimmed.Contains('\0'))
            throw new ArgumentException("Subject must not contain a NUL character.", nameof(subject));
        return trimmed;
    }

    private static void EnsureSubjectSupported(string code, string? subject)
    {
        if (subject is not null && PluginIssueAlerts.IsCoreMappedCode(code))
            throw new ArgumentException("A subject is not supported for issue codes mapped to core alert kinds.", nameof(subject));
    }

    private static string? NormaliseDocsUrl(string? docsUrl)
    {
        if (string.IsNullOrWhiteSpace(docsUrl)) return null;
        var trimmed = docsUrl.Trim();
        if (trimmed.Length > 2000
            || trimmed.Contains('\0')
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("DocsUrl must be an absolute HTTPS URL of 2000 characters or fewer.", nameof(docsUrl));
        }
        return trimmed;
    }

    private static IssueSeverity ToDomainSeverity(PluginAbstractionsIssueSeverity severity) => severity switch
    {
        PluginAbstractionsIssueSeverity.Info => IssueSeverity.Info,
        PluginAbstractionsIssueSeverity.Warning => IssueSeverity.Warning,
        PluginAbstractionsIssueSeverity.Error => IssueSeverity.Error,
        PluginAbstractionsIssueSeverity.Critical => IssueSeverity.Critical,
        _ => IssueSeverity.Info,
    };
}
