using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using StoredGrant = (System.Collections.Generic.IReadOnlyCollection<string> Codes, System.Collections.Generic.IReadOnlyCollection<string> DeviceTypes, System.Collections.Generic.IReadOnlyCollection<string> Hosts);

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginGenerationGuard
{
    IGeneration? BeginBuild();

    bool TryRegister(Guid instanceId, IGeneration? builtOn, Func<bool> publish);

    bool TryArm(string pluginTypeId, IGeneration? builtOn, Func<bool> publish);

    IPluginDispatchView OpenDispatch();
}

public interface IPluginDispatchView : IDisposable
{
    bool Admits(Guid instanceId, string pluginTypeId, long? runningConfigRevision);

    bool GrantIsCurrent<TState>(Guid repositoryId, string pluginTypeId, TState held, Func<TState, StoredGrant?, bool> matches);
}

internal sealed class PluginGenerationGuard(IClusterGenerations generations, IClusterScopeAccessor scopes) : IPluginGenerationGuard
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

    public IPluginDispatchView OpenDispatch()
    {
        IClusterScopeHandle? begun = null;
        try
        {
            if (scopes.Current is null)
                begun = scopes.BeginBackground();
            return new View(generations.TryPin(), begun);
        }
        catch
        {
            begun?.Dispose();
            throw;
        }
    }

    private static bool GrantMoved(IGeneration builtOn, IGeneration current, string pluginTypeId) =>
        !ReferenceEquals(
            builtOn.Get<PluginGrantState>(GrantAggregate).KeyState(pluginTypeId),
            current.Get<PluginGrantState>(GrantAggregate).KeyState(pluginTypeId));

    internal static bool SameType(string left, string right) =>
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private sealed class View(IGeneration? pin, IClusterScopeHandle? begun) : IPluginDispatchView
    {
        public bool Admits(Guid instanceId, string pluginTypeId, long? runningConfigRevision)
        {
            if (pin is null)
                return false;
            if (!pin.Get<PluginInstanceState>(InstanceAggregate).Rows.TryGetValue(instanceId, out var row) || !row.IsEnabled)
                return false;
            return runningConfigRevision is { } running && running >= row.ConfigRevision && SameType(row.PluginTypeId, pluginTypeId);
        }

        public bool GrantIsCurrent<TState>(Guid repositoryId, string pluginTypeId, TState held, Func<TState, StoredGrant?, bool> matches) =>
            pin is null || matches(held, pin.Get<PluginGrantState>(GrantAggregate).Lookup(repositoryId, pluginTypeId));

        public void Dispose() => begun?.Dispose();
    }
}
