using Reeve.PluginAbstractions.Alerts;

namespace PluginForPool;

public sealed class PoolSubscriberDisposableAlertSubscriber : ISystemAlertSubscriber, IDisposable
{
    public const string Code = "disposable";

    private string? probe;

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
    {
        if (alert.Code == Code)
        {
            probe = alert.Message;
            FixtureProbe.Write(probe, "delivered");
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (probe is not null)
        {
            FixtureProbe.Write(probe, "dispose");
        }
    }
}
