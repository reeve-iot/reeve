using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Alerts.Delivery;

public interface IAlertNotificationSinkResolver
{
    INotificationSink? Resolve(Guid sinkInstanceId);
}

public sealed class PluginAlertNotificationSinkResolver(IPluginInstanceManager plugins) : IAlertNotificationSinkResolver
{
    public INotificationSink? Resolve(Guid sinkInstanceId) => PluginCapabilities.Of<INotificationSink>(plugins.GetOutputPlugin(sinkInstanceId));
}
