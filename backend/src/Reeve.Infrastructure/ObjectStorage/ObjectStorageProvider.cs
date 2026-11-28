using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.ObjectStorage;

internal sealed class ObjectStorageProvider : IObjectStorageProvider
{
    internal const string CoreNamespacePrefix = "core:";

    private readonly IObjectStorageGate _gate;

    public ObjectStorageProvider(IObjectStorageGate gate)
    {
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
    }

    public IObjectStorage ForPluginType(string pluginTypeId)
    {
        ObjectStorageKeyValidator.ValidateNamespace(pluginTypeId, nameof(pluginTypeId));
        return new NamespacedObjectStorage(_gate, pluginTypeId);
    }

    public IObjectStorage ForCore(string subsystem)
    {
        if (string.IsNullOrEmpty(subsystem))
        {
            throw new ArgumentException("Core subsystem name must not be null or empty.", nameof(subsystem));
        }

        var ns = CoreNamespacePrefix + subsystem;
        return new NamespacedObjectStorage(_gate, ns);
    }
}
