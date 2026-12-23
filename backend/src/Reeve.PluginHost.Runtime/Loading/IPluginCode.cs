using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Loading;

internal interface IPluginCode
{
    IPluginFactory Factory(string pluginTypeId);

    IReadOnlyList<T> Registrations<T>()
        where T : class;

    IReadOnlyList<PluginAlertSubscriber> AlertSubscribers();

    InstanceCapabilities CapabilitiesOf(IReevePlugin plugin);

    void Retire();
}
