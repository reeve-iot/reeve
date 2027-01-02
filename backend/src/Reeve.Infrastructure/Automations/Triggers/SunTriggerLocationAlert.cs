using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed class SunTriggerLocationAlert(
    ReeveDbContext db,
    IFeatureConfig<HomeConfig> homeConfig,
    EfAlertRegistry alerts,
    ISystemClock clock) : IFollow<HomeLocationChanged>, IFollow<SunTriggersChanged>, IFollow<AutomationHoldsChanged>
{
    public const string Kind = "home.location_missing";

    private static readonly string SunTypeId = BuiltInTriggerTypes.Sun.ToLowerInvariant();

    Task IFollow<HomeLocationChanged>.HandleAsync(HomeLocationChanged happened, IEventContext context, CancellationToken ct) =>
        SettleAsync(ct);

    Task IFollow<SunTriggersChanged>.HandleAsync(SunTriggersChanged happened, IEventContext context, CancellationToken ct) =>
        SettleAsync(ct);

    Task IFollow<AutomationHoldsChanged>.HandleAsync(AutomationHoldsChanged happened, IEventContext context, CancellationToken ct) =>
        SettleAsync(ct);

    public async Task SettleAsync(CancellationToken cancellationToken)
    {
        var missing = await HomeLocation.IsMissingAsync(db, homeConfig, cancellationToken).ConfigureAwait(false);
        if (missing is null) return;
        var waiting = missing.Value
            ? await db.Automations.AsNoTracking()
                .Where(AutomationRun.Rule)
                .CountAsync(automation => automation.Triggers.Any(trigger => trigger.IsEnabled && trigger.TriggerTypeId.ToLower() == SunTypeId), cancellationToken)
                .ConfigureAwait(false)
            : 0;
        await AggregateAlert.SettleAsync(db, alerts, Kind, waiting == 0 ? null : RequestFor(waiting), clock.UtcNow, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static bool IsSun(string triggerTypeId) => string.Equals(triggerTypeId, SunTypeId, StringComparison.OrdinalIgnoreCase);

    internal static async Task NoteAsync(ReeveDbContext db, IFeatureConfig<HomeConfig> homeConfig, IBusinessEvents events,
        IReadOnlyCollection<Guid> automationIds, bool hasSunTrigger, CancellationToken cancellationToken)
    {
        if (!hasSunTrigger || await HomeLocation.IsMissingAsync(db, homeConfig, cancellationToken).ConfigureAwait(false) != true)
            return;

        events.Raise(db, new SunTriggersChanged([.. automationIds]));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private AlertRaiseRequest RequestFor(int waiting)
    {
        var kind = AlertKindCatalog.All[Kind];
        var message = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string> { ["n"] = waiting.ToString(CultureInfo.InvariantCulture) });
        return new AlertRaiseRequest(AggregateAlert.Fingerprint(Kind), kind.Severity!.Value,
            new AlertPayload(message, null, null, kind.DocumentationPath, JsonSerializer.Serialize(new { n = waiting })), clock.UtcNow);
    }
}
