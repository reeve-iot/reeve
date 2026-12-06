using Reeve.PluginAbstractions.Alerts;

namespace PluginForPool;

public sealed class PoolSubscriberNeedyAlertSubscriber(IFormatProvider unanswered) : ISystemAlertSubscriber
{
    public IFormatProvider Unanswered => unanswered;

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}
