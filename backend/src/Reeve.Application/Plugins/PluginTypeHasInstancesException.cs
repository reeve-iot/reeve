namespace Reeve.Application.Plugins;

public sealed class PluginTypeHasInstancesException(string pluginTypeId, IReadOnlyList<string> instanceNames)
    : Exception($"Plugin type '{pluginTypeId}' still has {instanceNames.Count} instance(s).")
{
    public string PluginTypeId { get; } = pluginTypeId;

    public IReadOnlyList<string> InstanceNames { get; } = instanceNames;
}
