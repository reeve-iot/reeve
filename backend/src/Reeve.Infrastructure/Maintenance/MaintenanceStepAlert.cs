using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;

namespace Reeve.Infrastructure.Maintenance;

internal sealed class MaintenanceStepAlert(IAlertRegistry alerts, IOpenAlertReader openAlerts, TimeProvider time)
{
    public const string KindCode = "background.step_failing";

    private const string StepParameter = "step";

    private static AlertKindDefinition Kind => AlertKindCatalog.All[KindCode];

    public Task RaiseAsync(string step, string error, CancellationToken cancellationToken)
    {
        var message = Kind.MessageTemplate
            .Replace("{step}", step, StringComparison.Ordinal)
            .Replace("{reason}", error, StringComparison.Ordinal);
        return alerts.RaiseAsync(
            new AlertRaiseRequest(
                Fingerprint(step),
                Kind.Severity!.Value,
                new AlertPayload(message, null, null, Kind.DocumentationPath, null),
                time.GetUtcNow()),
            cancellationToken: cancellationToken);
    }

    public Task ClearAsync(string step, CancellationToken cancellationToken) =>
        alerts.ClearAsync(Fingerprint(step).Hash, time.GetUtcNow(), cancellationToken: cancellationToken);

    public async Task ClearRemovedStepsAsync(IReadOnlyCollection<string> steps, CancellationToken cancellationToken)
    {
        foreach (var alert in await openAlerts.ListOpenAsync([KindCode], cancellationToken).ConfigureAwait(false))
        {
            if (!alert.Parameters.TryGetValue(StepParameter, out var step) || !steps.Contains(step))
            {
                await alerts.ClearAsync(alert.Fingerprint, time.GetUtcNow(), cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static AlertFingerprint Fingerprint(string step) =>
        AlertFingerprint.Create(Kind, new Dictionary<string, string?> { [StepParameter] = step });
}
