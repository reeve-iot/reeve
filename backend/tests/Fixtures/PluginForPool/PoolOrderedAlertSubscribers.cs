using Reeve.PluginAbstractions.Alerts;

namespace PluginForPool;

public sealed class PoolOrderedSecondAlertSubscriber : ISystemAlertSubscriber
{
    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}

public sealed class PoolOrderedFirstAlertSubscriber : ISystemAlertSubscriber
{
    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}
