using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.PluginHost.Storage;

internal sealed class PoolObjectStorageAccess(PoolObjectStorage storage) : IObjectStorageAccess
{
    public IObjectStorage Storage { get; } = storage;
}
