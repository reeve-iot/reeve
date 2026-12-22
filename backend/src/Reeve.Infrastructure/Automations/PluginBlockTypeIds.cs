using Reeve.Application.Workflows;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Automations;

public sealed class PluginBlockTypeIds(PluginRuntimeRecords records, WorkflowBlockRegistry registry) : IPluginBlockTypeIds
{
    public IReadOnlySet<string> Read(string pluginTypeId)
    {
        var ids = registry.OwnedBy(pluginTypeId).Select(factory => factory.BlockTypeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (records.Read(pluginTypeId).Retirement is { } retired)
        {
            ids.UnionWith(retired.BlockTypeIds);
        }

        return ids;
    }
}
