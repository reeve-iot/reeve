using Microsoft.Extensions.DependencyInjection;
using Reeve.PluginAbstractions.Alerts;

namespace PluginForPool;

public sealed class PoolSubscriberActivatorThrowingAlertSubscriber : ISystemAlertSubscriber
{
    public PoolSubscriberActivatorThrowingAlertSubscriber() =>
        ActivatorUtilities.CreateFactory(typeof(PoolSubscriberNeedyAlertSubscriber), [typeof(int)]);

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}
