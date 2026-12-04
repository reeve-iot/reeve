using Reeve.PluginAbstractions.Alerts;

namespace PluginForPool;

public sealed class PoolSubscriberBlockingDisposeAlertSubscriber : ISystemAlertSubscriber, IDisposable
{
    private string? probe;

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
    {
        if (Path.IsPathRooted(alert.Message))
        {
            probe = alert.Message;
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (probe is not null)
        {
            File.AppendAllText(probe, "dispose-entered\n");
            FixtureGates.WaitForFile(probe + ".gate", FixtureGates.Bound);
        }
    }
}
