using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal sealed class DisabledAutomationAlerts(ReeveDbContext db, EfAlertRegistry alerts, ISystemClock clock) : IFollow<AutomationHoldsChanged>
{
    private const string DisabledKind = "automation.disabled";
    private const string ResumedKind = "automation.resumed";

    public Task HandleAsync(AutomationHoldsChanged happened, IEventContext context, CancellationToken ct) =>
        SettleAsync(happened.AutomationIds, happened.Resumed, ct);

    public async Task SettleAsync(IReadOnlyCollection<Guid> automationIds, IReadOnlyCollection<Guid> resumed,
        CancellationToken cancellationToken)
    {
        var ids = automationIds.Concat(resumed).Distinct().ToArray();
        if (ids.Length == 0) return;
        var automations = await db.Automations.AsNoTracking().Include(automation => automation.Holds).AsSingleQuery()
            .Where(automation => ids.Contains(automation.Id)).ToDictionaryAsync(automation => automation.Id, cancellationToken);
        var raises = new List<AlertRaiseRequest>();
        var clears = new List<string>();
        foreach (var id in ids)
        {
            if (automations.TryGetValue(id, out var automation) && automation is { IsEnabled: true, Holds.Count: > 0 })
                raises.Add(Disabled(automation));
            else clears.Add(Fingerprint(DisabledKind, id).Hash);
        }

        foreach (var id in resumed.Distinct())
        {
            if (!automations.TryGetValue(id, out var automation) || automation.Holds.Count > 0) continue;
            var record = Resumed(automation);
            raises.Add(record);
            clears.Add(record.Fingerprint.Hash);
        }

        await alerts.SettleWithinAsync(raises, clears, clock.UtcNow, cancellationToken);
    }

    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        var parameters = await db.AlertRows.AsNoTracking().Where(row => row.Kind == DisabledKind && row.State == AlertState.Open)
            .Select(row => row.ParametersJson).ToListAsync(cancellationToken);
        var ids = (await db.Automations.AsNoTracking().Where(item => item.IsEnabled && item.Holds.Any())
            .Select(item => item.Id).ToListAsync(cancellationToken)).ToHashSet();
        foreach (var json in parameters)
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (values is not null && values.TryGetValue("automationId", out var raw) && Guid.TryParse(raw, out var id)) ids.Add(id);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await SettleAsync(ids.Order().ToArray(), [], cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ids.Count;
    }

    private static AlertFingerprint Fingerprint(string kind, Guid automationId) =>
        AlertFingerprint.Create(AlertKindCatalog.All[kind], new Dictionary<string, string?> { ["automationId"] = automationId.ToString("D") });

    private AlertRaiseRequest Disabled(Automation automation)
    {
        var kind = AlertKindCatalog.All[DisabledKind];
        var message = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
        {
            ["name"] = automation.Name,
            ["reason"] = string.Join("; ", automation.Holds.OrderBy(hold => AutomationHoldSettlement.RankOf(hold.Reason))
                .Select(hold => AutomationDisabledReasons.Explain(hold.Reason, hold.Detail))),
        });
        return new AlertRaiseRequest(Fingerprint(DisabledKind, automation.Id), IssueSeverity.Error,
            new AlertPayload(Bounded(message), null, null, kind.DocumentationPath, null), clock.UtcNow);
    }

    private AlertRaiseRequest Resumed(Automation automation)
    {
        var kind = AlertKindCatalog.All[ResumedKind];
        var message = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string> { ["name"] = automation.Name });
        return new AlertRaiseRequest(Fingerprint(ResumedKind, automation.Id), IssueSeverity.Info,
            new AlertPayload(message, null, null, kind.DocumentationPath, null), clock.UtcNow);
    }

    private static string Bounded(string message)
    {
        if (message.Length <= AlertRaiseValidator.MessageLength) return message;
        var cut = AlertRaiseValidator.MessageLength - 1;
        if (char.IsHighSurrogate(message[cut - 1])) cut--;
        return message[..cut] + "…";
    }
}
