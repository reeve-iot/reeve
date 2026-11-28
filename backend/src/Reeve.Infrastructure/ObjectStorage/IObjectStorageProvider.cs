using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage;

internal interface IObjectStorageProvider
{
    IObjectStorage ForPluginType(string pluginTypeId);

    IObjectStorage ForCore(string subsystem);
}
