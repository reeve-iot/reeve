using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Automations;

public sealed record UnarmedTrigger(
    Guid TriggerId,
    Guid AutomationId,
    string TriggerTypeId,
    TriggerArmFailure Failure,
    bool Persistent,
    string? PoolId = null);

public interface ITriggerArmAlertFacts
{
    Task<IReadOnlyDictionary<Guid, string>> ReadAutomationNamesAsync(IReadOnlyCollection<Guid> automationIds, CancellationToken cancellationToken);
}

public sealed class EfTriggerArmAlertFacts(ReeveDbContext db) : ITriggerArmAlertFacts
{
    public async Task<IReadOnlyDictionary<Guid, string>> ReadAutomationNamesAsync(
        IReadOnlyCollection<Guid> automationIds, CancellationToken cancellationToken) =>
        await db.Automations.AsNoTracking()
            .Where(automation => automationIds.Contains(automation.Id))
            .Select(automation => new { automation.Id, automation.Name })
            .ToDictionaryAsync(automation => automation.Id, automation => automation.Name, cancellationToken)
            .ConfigureAwait(false);
}

public sealed class TriggerArmAlerts(
    ITriggerArmAlertFacts facts,
    IAlertRegistry alerts,
    IOpenAlertReader openAlerts,
    ISystemClock clock,
    ILogger<TriggerArmAlerts> logger)
{
    public const string Kind = "automation.trigger_unarmed";
    public const string PooledKind = "automation.pooled_trigger_unarmed";
    internal const int MaxReasonLength = 200;

    private sealed record Desired(AlertFingerprint Fingerprint, string Message, int Count, string Name, string Reasons);

    private sealed record AlertShape(
        string Kind,
        Func<UnarmedTrigger, IReadOnlyDictionary<string, string?>> KeyOf,
        Func<OpenAlertRef, bool> OwnsOpen,
        Func<UnarmedTrigger, IReadOnlyDictionary<string, string>> ExtraVariables);

    private static readonly AlertShape UnarmedShape = new(
        Kind,
        trigger => new Dictionary<string, string?> { ["automationId"] = trigger.AutomationId.ToString("D") },
        _ => true,
        _ => new Dictionary<string, string>());

    public Task<bool> ReconcileAsync(IReadOnlyCollection<UnarmedTrigger> failing, CancellationToken cancellationToken) =>
        ReconcileAsync(UnarmedShape, failing, cancellationToken);

    public Task<bool> ReconcilePooledAsync(
        IReadOnlyCollection<UnarmedTrigger> failing, Func<string, bool> hostsPool, CancellationToken cancellationToken) =>
        ReconcileAsync(
            new AlertShape(
                PooledKind,
                trigger => new Dictionary<string, string?>
                {
                    ["automationId"] = trigger.AutomationId.ToString("D"),
                    ["poolId"] = trigger.PoolId,
                },
                alert => alert.Parameters.TryGetValue("poolId", out var poolId) && hostsPool(poolId),
                trigger => new Dictionary<string, string> { ["pool"] = trigger.PoolId ?? string.Empty }),
            failing,
            cancellationToken);

    private async Task<bool> ReconcileAsync(
        AlertShape shape, IReadOnlyCollection<UnarmedTrigger> failing, CancellationToken cancellationToken)
    {
        var kind = AlertKindCatalog.All[shape.Kind];
        var open = (await openAlerts.ListOpenAsync([shape.Kind], cancellationToken).ConfigureAwait(false))
            .Where(shape.OwnsOpen)
            .ToDictionary(item => item.Fingerprint, StringComparer.Ordinal);

        var byAlert = failing
            .GroupBy(trigger => FingerprintOf(kind, shape.KeyOf(trigger)))
            .Select(group => (Fingerprint: group.Key, First: group.First(), Triggers: group.ToList()))
            .ToList();
        var stillFailing = byAlert.Select(group => group.Fingerprint.Hash).ToHashSet(StringComparer.Ordinal);
        var persistent = byAlert
            .Select(group => (group.Fingerprint, group.First, Triggers: group.Triggers.Where(trigger => trigger.Persistent).ToList()))
            .Where(group => group.Triggers.Count > 0)
            .ToList();

        var desired = new List<Desired>();
        if (persistent.Count > 0)
        {
            var names = await facts.ReadAutomationNamesAsync(
                persistent.Select(group => group.First.AutomationId).Distinct().ToArray(), cancellationToken).ConfigureAwait(false);
            foreach (var (fingerprint, first, triggers) in persistent)
            {
                if (!names.TryGetValue(first.AutomationId, out var name)) continue;
                var reasons = string.Join("; ", triggers
                    .Select(Describe).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
                var count = triggers.Count.ToString(CultureInfo.InvariantCulture);
                var variables = new Dictionary<string, string>(shape.ExtraVariables(first))
                {
                    ["name"] = name,
                    ["n"] = count,
                    ["reasons"] = reasons,
                };
                var message = AlertMessages.Fill(kind.MessageTemplate, variables);
                desired.Add(new Desired(fingerprint, message, triggers.Count, name, reasons));
            }
        }

        var now = clock.UtcNow;
        var applied = true;
        foreach (var alert in desired)
        {
            if (open.TryGetValue(alert.Fingerprint.Hash, out var existing)
                && Read(existing.MetadataJson) == (alert.Count, alert.Name, alert.Reasons)) continue;
            try
            {
                await alerts.RaiseAsync(new AlertRaiseRequest(alert.Fingerprint, kind.Severity!.Value,
                    new AlertPayload(alert.Message, null, null, kind.DocumentationPath,
                        JsonSerializer.Serialize(new { n = alert.Count, name = alert.Name, reasons = alert.Reasons })), now),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "The {Kind} alert {Fingerprint} was not raised; the next sync retries.", shape.Kind, alert.Fingerprint.Hash);
                applied = false;
            }
        }

        foreach (var stale in open.Values.Where(item => !stillFailing.Contains(item.Fingerprint)))
        {
            try { await alerts.ClearAsync(stale.Fingerprint, now, cancellationToken: cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "The {Kind} alert {Fingerprint} was not cleared; the next sync retries.", shape.Kind, stale.Fingerprint);
                applied = false;
            }
        }

        return applied;
    }

    private static AlertFingerprint FingerprintOf(AlertKindDefinition kind, IReadOnlyDictionary<string, string?> key) =>
        AlertFingerprint.Create(kind, key);

    private static string Describe(UnarmedTrigger trigger) => trigger.Failure.Reason switch
    {
        TriggerArmFailureReason.TypeNotRegistered when trigger.PoolId is not null =>
            $"trigger type '{trigger.TriggerTypeId}' is not registered at the pool's host (refused or withdrawn; the plugin's fault names why)",
        TriggerArmFailureReason.TypeNotRegistered => $"trigger type '{trigger.TriggerTypeId}' is not installed",
        TriggerArmFailureReason.TimedOut => $"'{trigger.TriggerTypeId}' did not finish starting in time",
        _ => Bound($"'{trigger.TriggerTypeId}' failed to start: {trigger.Failure.Message}"),
    };

    private static string Bound(string text) =>
        text.Length <= MaxReasonLength ? text : text[..(MaxReasonLength - 1)] + "…";

    private static (int?, string?, string?) Read(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return (null, null, null);
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null, null);
            int? count = root.TryGetProperty("n", out var n) && n.TryGetInt32(out var value) ? value : null;
            string? Text(string property) =>
                root.TryGetProperty(property, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;
            return (count, Text("name"), Text("reasons"));
        }
        catch (JsonException) { return (null, null, null); }
    }
}
