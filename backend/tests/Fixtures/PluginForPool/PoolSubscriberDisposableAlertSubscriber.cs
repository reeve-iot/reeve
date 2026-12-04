using Reeve.PluginAbstractions.Alerts;

namespace PluginForPool;

public sealed class PoolSubscriberDisposableAlertSubscriber : ISystemAlertSubscriber, IDisposable
{
    private string? probe;

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
    {
        if (Path.IsPathRooted(alert.Message))
        {
            probe = alert.Message;
            File.AppendAllText(probe, "delivered\n");
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (probe is not null)
        {
            File.AppendAllText(probe, "dispose\n");
        }
    }
}
