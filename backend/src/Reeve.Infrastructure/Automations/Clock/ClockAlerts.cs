using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;

namespace Reeve.Infrastructure.Automations.Clock;

internal sealed partial class ClockAlerts(IServiceScopeFactory scopes, TimeProvider time, ILogger<ClockAlerts> logger)
{
    public const string MissedKind = "automation.schedule_missed";

    public async Task RaiseMissedAsync(ClockTrigger trigger, DateTimeOffset occurrence, TimeZoneInfo zone, CancellationToken cancellationToken)
    {
        var local = TimeZoneInfo.ConvertTime(occurrence, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        LogMissed(logger, trigger.AutomationId, trigger.Id, local);
        var kind = AlertKindCatalog.All[MissedKind];
        var message = AlertMessages.Fill(
            kind.MessageTemplate, new Dictionary<string, string> { ["name"] = trigger.AutomationName, ["time"] = local });
        var fingerprint = AlertFingerprint.Create(
            kind, new Dictionary<string, string?> { ["automationId"] = trigger.AutomationId.ToString("D") });
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAlertRegistry>().RaiseAsync(
            new AlertRaiseRequest(
                fingerprint, kind.Severity!.Value, new AlertPayload(message, null, null, kind.DocumentationPath, null), time.GetUtcNow()),
            cancellationToken: cancellationToken);
    }

    public async Task ReconcileFaultsAsync(IReadOnlyCollection<ClockTrigger> triggers, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var failing = triggers
            .Select(trigger => (Trigger: trigger, Failure: FailureOf(trigger, now)))
            .Where(checkedTrigger => checkedTrigger.Failure is not null)
            .Select(faulty => new UnarmedTrigger(
                faulty.Trigger.Id, faulty.Trigger.AutomationId, faulty.Trigger.TriggerTypeId, faulty.Failure!, Persistent: true))
            .ToList();
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TriggerArmAlerts>().ReconcileAsync(failing, cancellationToken);
    }

    private static TriggerArmFailure? FailureOf(ClockTrigger trigger, DateTimeOffset now)
    {
        if (!BuiltInTriggerTypes.Exists(trigger.TriggerTypeId))
        {
            return new TriggerArmFailure(TriggerArmFailureReason.TypeNotRegistered, null, now);
        }

        return TriggerFaults.Of(trigger.TriggerTypeId, trigger.ConfigurationJson) is { } fault
            ? new TriggerArmFailure(TriggerArmFailureReason.Faulted, fault, now)
            : null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Automation {AutomationId} did not run at {Occurrence} for its schedule {TriggerId}: Reeve was not available then, or the start failed.")]
    private static partial void LogMissed(ILogger logger, Guid automationId, Guid triggerId, string occurrence);
}
