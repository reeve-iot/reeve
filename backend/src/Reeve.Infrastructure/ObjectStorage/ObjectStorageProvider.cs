using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage;

internal sealed class ObjectStorageProvider : IObjectStorageProvider
{
    internal const string CoreNamespacePrefix = "core:";

    private readonly ObjectStorageStateCache _states;
    private readonly IObjectStorageBackendResolver _backends;

    public ObjectStorageProvider(ObjectStorageStateCache states, IObjectStorageBackendResolver backends)
    {
        _states = states ?? throw new ArgumentNullException(nameof(states));
        _backends = backends ?? throw new ArgumentNullException(nameof(backends));
    }

    public IObjectStorage ForPluginType(string pluginTypeId)
    {
        ObjectStorageKeyValidator.ValidateNamespace(pluginTypeId, nameof(pluginTypeId));
        return new NamespacedObjectStorage(_states, _backends, pluginTypeId);
    }

    public IObjectStorage ForCore(string subsystem)
    {
        if (string.IsNullOrEmpty(subsystem))
        {
            throw new ArgumentException("Core subsystem name must not be null or empty.", nameof(subsystem));
        }

        var ns = CoreNamespacePrefix + subsystem;
        return new NamespacedObjectStorage(_states, _backends, ns);
    }
}
