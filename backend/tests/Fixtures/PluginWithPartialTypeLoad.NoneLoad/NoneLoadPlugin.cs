using PluginWithPartialTypeLoad.Missing;
using Reeve.PluginAbstractions.Alerts;

namespace PluginWithPartialTypeLoad.NoneLoad;

public sealed class NoneLoadAlertSubscriber : MissingBase, ISystemAlertSubscriber
{
    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}

public sealed class NoneLoadBlocks : MissingBase
{
}
