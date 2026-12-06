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
    bool Persistent);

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
    internal const int MaxReasonLength = 200;

    private sealed record Desired(AlertFingerprint Fingerprint, string Message, int Count, string Name, string Reasons);

    public async Task<bool> ReconcileAsync(IReadOnlyCollection<UnarmedTrigger> failing, CancellationToken cancellationToken)
    {
        var kind = AlertKindCatalog.All[Kind];
        var open = (await openAlerts.ListOpenAsync([Kind], cancellationToken).ConfigureAwait(false))
            .ToDictionary(item => item.Fingerprint, StringComparer.Ordinal);

        var byAutomation = failing.GroupBy(trigger => trigger.AutomationId).ToList();
        var stillFailing = byAutomation.Select(group => FingerprintOf(kind, group.Key).Hash).ToHashSet(StringComparer.Ordinal);
        var persistent = byAutomation
            .Select(group => (AutomationId: group.Key, Triggers: group.Where(trigger => trigger.Persistent).ToList()))
            .Where(group => group.Triggers.Count > 0)
            .ToList();

        var desired = new List<Desired>();
        if (persistent.Count > 0)
        {
            var names = await facts.ReadAutomationNamesAsync(
                persistent.Select(group => group.AutomationId).ToArray(), cancellationToken).ConfigureAwait(false);
            foreach (var (automationId, triggers) in persistent)
            {
                if (!names.TryGetValue(automationId, out var name)) continue;
                var reasons = string.Join("; ", triggers
                    .Select(Describe).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
                var count = triggers.Count.ToString(CultureInfo.InvariantCulture);
                var message = AlertMessages.Fill(kind.MessageTemplate,
                    new Dictionary<string, string> { ["name"] = name, ["n"] = count, ["reasons"] = reasons });
                desired.Add(new Desired(FingerprintOf(kind, automationId), message, triggers.Count, name, reasons));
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
                logger.LogWarning(exception, "The {Kind} alert {Fingerprint} was not raised; the next sync retries.", Kind, alert.Fingerprint.Hash);
                applied = false;
            }
        }

        foreach (var stale in open.Values.Where(item => !stillFailing.Contains(item.Fingerprint)))
        {
            try { await alerts.ClearAsync(stale.Fingerprint, now, cancellationToken: cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "The {Kind} alert {Fingerprint} was not cleared; the next sync retries.", Kind, stale.Fingerprint);
                applied = false;
            }
        }

        return applied;
    }

    private static AlertFingerprint FingerprintOf(AlertKindDefinition kind, Guid automationId) =>
        AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["automationId"] = automationId.ToString("D") });

    private static string Describe(UnarmedTrigger trigger) => trigger.Failure.Reason switch
    {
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
