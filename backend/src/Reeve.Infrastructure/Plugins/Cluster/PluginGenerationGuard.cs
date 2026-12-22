using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginGenerationGuard
{
    IGeneration? BeginBuild();

    bool TryRegister(Guid instanceId, IGeneration? builtOn, Func<bool> publish);

    bool TryArm(string pluginTypeId, IGeneration? builtOn, Func<bool> publish);
}

internal sealed class PluginGenerationGuard(IClusterGenerations generations) : IPluginGenerationGuard
{
    private const string InstanceAggregate = "plugin_instance";
    private const string GrantAggregate = "plugin_grant";

    public IGeneration? BeginBuild() => generations.Current;

    public bool TryArm(string pluginTypeId, IGeneration? builtOn, Func<bool> publish)
    {
        if (generations.Current is null)
            return publish();
        if (builtOn is null)
            return false;

        var published = false;
        DeferredActivation.ActivateKey<PluginGrantState, PluginGrantTypeState>(
            generations, builtOn, GrantAggregate, state => state.KeyState(pluginTypeId),
            builtOn.Get<PluginGrantState>(GrantAggregate).KeyState(pluginTypeId), _ => published = publish());
        return published;
    }

    public bool TryRegister(Guid instanceId, IGeneration? builtOn, Func<bool> publish)
    {
        var current = generations.Current;
        if (current is null)
            return publish();
        if (builtOn is null)
            return false;

        var built = builtOn.Get<PluginInstanceState>(InstanceAggregate).KeyState(instanceId);
        while (true)
        {
            var published = false;
            if (current.TryActivate(InstanceAggregate, () =>
                {
                    var now = generations.Current!;
                    if (!built.Equals(now.Get<PluginInstanceState>(InstanceAggregate).KeyState(instanceId))
                        || GrantMoved(builtOn, now, built.PluginTypeId))
                        return;
                    published = publish();
                }))
            {
                return published;
            }

            var next = generations.Current;
            if (next is null || ReferenceEquals(next, current))
                return false;
            current = next;
        }
    }

    private static bool GrantMoved(IGeneration builtOn, IGeneration current, string pluginTypeId) =>
        !ReferenceEquals(
            builtOn.Get<PluginGrantState>(GrantAggregate).KeyState(pluginTypeId),
            current.Get<PluginGrantState>(GrantAggregate).KeyState(pluginTypeId));
}
