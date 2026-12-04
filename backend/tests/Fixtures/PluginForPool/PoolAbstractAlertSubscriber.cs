using Reeve.PluginAbstractions.Alerts;

namespace PluginForPool;

public abstract class PoolAbstractAlertSubscriber : ISystemAlertSubscriber
{
    public abstract Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct);
}
