using Reeve.PluginAbstractions.Alerts;

namespace PluginForPool;

public sealed class PoolSubscriberBlockingDisposeAlertSubscriber : ISystemAlertSubscriber, IDisposable
{
    public const string Code = "blocking-dispose";

    private string? probe;

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
    {
        if (alert.Code == Code)
        {
            probe = alert.Message;
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (probe is not null)
        {
            FixtureProbe.Write(probe, "dispose-entered");
            FixtureGates.WaitForFile(probe + ".gate", FixtureGates.Bound);
        }
    }
}
