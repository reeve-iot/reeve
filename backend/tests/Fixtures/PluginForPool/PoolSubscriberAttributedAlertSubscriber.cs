using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

namespace PluginForPool;

public sealed class PoolSubscriberAttributedAlertSubscriber : ISystemAlertSubscriber
{
    private readonly IPluginHostServices? host;
    private readonly string constructor;

    public PoolSubscriberAttributedAlertSubscriber(ILoggerFactory loggerFactory)
    {
        constructor = "logger-factory";
    }

    [ActivatorUtilitiesConstructor]
    public PoolSubscriberAttributedAlertSubscriber(IPluginHostServices host)
    {
        this.host = host;
        constructor = "host-services";
    }

    public async Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
    {
        if (host is not null)
        {
            await host.AuditSink.WriteAsync($"constructor.{constructor}", "alert", cancellationToken: ct);
        }
    }
}
