using Reeve.PluginAbstractions.Alerts;

namespace PluginForPool;

public sealed class PoolRecordingAlertSubscriber : ISystemAlertSubscriber
{
    public const string ConstructionLog = "POOL_SUBSCRIBER_CONSTRUCTION_LOG";

    public PoolRecordingAlertSubscriber()
    {
        if (Environment.GetEnvironmentVariable(ConstructionLog) is { } path)
        {
            File.AppendAllText(path, "constructed" + Environment.NewLine);
        }
    }

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}
