using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

namespace PluginForPool;

public sealed class PoolSubscriberLocatingAlertSubscriber : ISystemAlertSubscriber
{
    public const string NotifyCode = "locate-notify";

    private readonly IPluginHostServices host;
    private readonly IOutputPluginLocator locator;

    public PoolSubscriberLocatingAlertSubscriber(IPluginHostServices host)
    {
        this.host = host;
        locator = host.TryGet<IOutputPluginLocator>()
            ?? throw new InvalidOperationException("The host serves no output plugin locator.");
    }

    public async Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
    {
        if (alert.Code != NotifyCode)
        {
            return;
        }

        var sinks = locator.GetOutputPlugins()
            .Where(entry => entry.Plugin.GetType().FullName == typeof(PoolFixturePlugin).FullName)
            .Select(entry => entry.Plugin)
            .OfType<INotificationSink>()
            .ToList();
        foreach (var sink in sinks)
        {
            await sink.SendNotificationAsync(alert.Message, alert.Code, cancellationToken: ct);
        }

        await host.AuditSink.WriteAsync($"located.{sinks.Count}", "alert", cancellationToken: ct);
    }
}
