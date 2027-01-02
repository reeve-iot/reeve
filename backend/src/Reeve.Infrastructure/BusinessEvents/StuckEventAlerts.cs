using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.BusinessEvents;

internal sealed partial class StuckEventAlerts(
    ReeveDbContext db,
    IAlertRegistry alerts,
    IOpenAlertReader openAlerts,
    TimeProvider time,
    ILogger<StuckEventAlerts> logger)
{
    public const string KindCode = "events.not_delivered";

    public const int AfterAttempts = 3;

    private const int ReasonLength = 1000;

    private static AlertKindDefinition Kind => AlertKindCatalog.All[KindCode];

    public async Task<string[]> ClearRecoveredAsync(BusinessEventRow row, string[] missing, CancellationToken ct)
    {
        if (row.Attempts < AfterAttempts)
        {
            return [];
        }

        var uncleared = new List<string>();
        foreach (var domain in row.FailingDomains.Except(missing))
        {
            try
            {
                await ClearUnlessHeldElsewhereAsync(row, domain, ct);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                LogNotCleared(logger, exception, row.Type, domain);
                uncleared.Add(domain);
            }
        }

        return [.. uncleared];
    }

    public async Task RaiseAsync(BusinessEventRow row, string[] missing, DeliveryFailures failures, CancellationToken ct)
    {
        if (row.Attempts + 1 < AfterAttempts)
        {
            return;
        }

        foreach (var domain in missing)
        {
            try
            {
                await RaiseUnlessSaidAsync(row.Type, domain, failures.ReasonFor(domain), ct);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                LogNotRaised(logger, exception, row.Type, domain);
            }
        }
    }

    private async Task ClearUnlessHeldElsewhereAsync(BusinessEventRow row, string domain, CancellationToken ct)
    {
        var held = await db.Set<BusinessEventRow>().AnyAsync(
            other => other.Id != row.Id
                && other.Type == row.Type
                && other.Attempts >= AfterAttempts
                && other.FailingDomains.Contains(domain),
            ct);
        if (!held)
        {
            await alerts.ClearAsync(Fingerprint(row.Type, domain).Hash, time.GetUtcNow(), cancellationToken: ct);
        }
    }

    private async Task RaiseUnlessSaidAsync(string type, string domain, string reason, CancellationToken ct)
    {
        var fingerprint = Fingerprint(type, domain);
        var message = Kind.MessageTemplate
            .Replace("{event}", type, StringComparison.Ordinal)
            .Replace("{domain}", domain, StringComparison.Ordinal)
            .Replace("{reason}", Shortened(reason), StringComparison.Ordinal);
        var open = await openAlerts.ListOpenAsync([KindCode], ct);
        if (open.Any(alert => alert.Fingerprint == fingerprint.Hash && alert.Says(message, null)))
        {
            return;
        }

        await alerts.RaiseAsync(
            new AlertRaiseRequest(
                fingerprint,
                Kind.Severity!.Value,
                new AlertPayload(message, null, null, Kind.DocumentationPath, null),
                time.GetUtcNow()),
            cancellationToken: ct);
    }

    private static string Shortened(string reason)
    {
        var line = reason.ReplaceLineEndings(" ").Replace("\0", string.Empty, StringComparison.Ordinal).TrimEnd('.', ' ');
        return line.Length <= ReasonLength ? line : line[..ReasonLength];
    }

    private static AlertFingerprint Fingerprint(string type, string domain) =>
        AlertFingerprint.Create(Kind, new Dictionary<string, string?> { ["event"] = type, ["domain"] = domain });

    [LoggerMessage(Level = LogLevel.Warning, Message = "The alert for the business event {Type}, not delivered to {Domain}, was not raised; the next attempt raises it.")]
    private static partial void LogNotRaised(ILogger logger, Exception exception, string type, string domain);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The alert for the business event {Type}, delivered to {Domain} now, was not cleared; the event is kept until it is.")]
    private static partial void LogNotCleared(ILogger logger, Exception exception, string type, string domain);
}
