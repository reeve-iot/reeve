using Reeve.Contracts;

namespace Reeve.Mobile.Core.Services.ActionFlows;

public sealed record ActionFlowEntry(Guid InstanceId, string InstanceName, string ActionId, string Label, string Capability);

public static class ActionFlowCatalog
{
    public static IReadOnlyList<ActionFlowEntry> Derive(
        IEnumerable<PluginInstanceResponse> instances, ClientValueFulfillerRegistry fulfillers)
    {
        var entries = new List<ActionFlowEntry>();
        foreach (var instance in instances.Where(instance => instance.IsEnabled))
        {
            foreach (var action in instance.InstanceActions ?? [])
            {
                if (action.Kind == PluginInstanceActionKind.Flow
                    && !string.IsNullOrWhiteSpace(action.ActionId)
                    && fulfillers.Supports(action.RequiredClientCapability))
                {
                    entries.Add(new ActionFlowEntry(
                        instance.Id, instance.DisplayName, action.ActionId, action.Label, action.RequiredClientCapability!));
                }
            }
        }

        return entries;
    }
}
