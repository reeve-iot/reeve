namespace Reeve.Application.Alerts;

public interface IPluginRollAlertClearer
{
    Task ClearRollAsync(Guid instanceId, string code, Guid intentId, CancellationToken cancellationToken);
}
