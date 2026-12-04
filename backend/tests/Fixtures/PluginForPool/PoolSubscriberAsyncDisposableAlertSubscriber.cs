using Reeve.PluginAbstractions.Alerts;

namespace PluginForPool;

public sealed class PoolSubscriberAsyncDisposableAlertSubscriber : ISystemAlertSubscriber, IAsyncDisposable, IDisposable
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
            File.AppendAllText(probe, line + "\n");
        }
    }
}
