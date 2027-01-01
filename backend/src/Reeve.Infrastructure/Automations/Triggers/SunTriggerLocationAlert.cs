using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed partial class SunTriggerLocationAlert(
    ReeveDbContext db,
    IFeatureConfig<HomeConfig> homeConfig,
    IAlertRegistry alerts,
    IOpenAlertReader openAlerts,
    ISystemClock clock,
    ILogger<SunTriggerLocationAlert> logger)
{
    public const string Kind = "home.location_missing";

    private static readonly string SunTypeId = BuiltInTriggerTypes.Sun.ToLowerInvariant();

    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        if (homeConfig.TryGet() is not { } home)
        {
            return;
        }

        var kind = AlertKindCatalog.All[Kind];
        var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?>());
        var open = (await openAlerts.ListOpenAsync([Kind], cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => item.Fingerprint == fingerprint.Hash);
        var waiting = home.Latitude is null || home.Longitude is null
            ? await db.Automations.AsNoTracking()
                .Where(AutomationRun.Rule)
                .CountAsync(automation => automation.Triggers.Any(trigger => trigger.IsEnabled && trigger.TriggerTypeId.ToLower() == SunTypeId), cancellationToken)
                .ConfigureAwait(false)
            : 0;
        var now = clock.UtcNow;

        if (waiting == 0)
        {
            if (open is not null)
            {
                await alerts.ClearAsync(open.Fingerprint, now, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (open is not null && CountOf(open.MetadataJson) == waiting)
        {
            return;
        }

        var message = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string> { ["n"] = waiting.ToString(CultureInfo.InvariantCulture) });
        await alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, kind.Severity!.Value,
            new AlertPayload(message, null, null, kind.DocumentationPath, JsonSerializer.Serialize(new { n = waiting })), now),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        LogHomeLocationAlertRaised(logger, Kind, waiting);
    }

    private static int? CountOf(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(metadataJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("n", out var n) && n.TryGetInt32(out var value) ? value : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Raised {Kind}: {Count} automations wait for the home location.")]
    private static partial void LogHomeLocationAlertRaised(ILogger logger, string kind, int count);
}
