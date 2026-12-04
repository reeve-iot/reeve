using Reeve.PluginAbstractions.Alerts;

namespace PluginForPool;

public sealed class PoolSubscriberThrowingConstructorAlertSubscriber : ISystemAlertSubscriber
{
    public PoolSubscriberThrowingConstructorAlertSubscriber() =>
        throw new InvalidOperationException("Fixture: this subscriber's constructor throws.");

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}
