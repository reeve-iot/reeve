using Reeve.PluginAbstractions.Alerts;

namespace PluginForPool;

public sealed class PoolSubscriberAsyncDisposableAlertSubscriber : ISystemAlertSubscriber, IAsyncDisposable, IDisposable
{
    public const string Code = "async-disposable";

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

    public ValueTask DisposeAsync()
    {
        Append("dispose-async");
        return ValueTask.CompletedTask;
    }

    public void Dispose() => Append("dispose");

    private void Append(string line)
    {
        if (probe is not null)
        {
            FixtureProbe.Write(probe, line);
        }
    }
}
