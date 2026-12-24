using Reeve.PluginHost.Loading;

namespace Reeve.PluginHost.Native;

internal abstract class OperationGroup
{
    public virtual void Register(OperationRegistry operations)
    {
    }

    public virtual IEnumerable<object> Registrations(NativeType type) => [];

    public virtual IEnumerable<PluginAlertSubscriber> AlertSubscribers(NativeType type) => [];
}
