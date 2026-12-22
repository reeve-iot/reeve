using Reeve.Application.Generations;
using StoredGrant = (System.Collections.Generic.IReadOnlyCollection<string> Codes, System.Collections.Generic.IReadOnlyCollection<string> DeviceTypes, System.Collections.Generic.IReadOnlyCollection<string> Hosts);

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginGenerationGuard
{
    PluginConfig? BeginBuild();

    bool TryRegister(Guid instanceId, PluginConfig? builtOn, Func<bool> publish);

    bool TryArm(string pluginTypeId, PluginConfig? builtOn, Func<bool> publish);

    IPluginDispatchView OpenDispatch();
}

public interface IPluginDispatchView
{
    bool Admits(Guid instanceId, string pluginTypeId, long? runningConfigRevision);

    bool GrantIsCurrent<TState>(Guid repositoryId, string pluginTypeId, TState held, Func<TState, StoredGrant?, bool> matches);
}

internal sealed class PluginGenerationGuard(IConfigView<PluginConfig> view) : IPluginGenerationGuard
{
    public PluginConfig? BeginBuild() => view.TryGet();

    public bool TryArm(string pluginTypeId, PluginConfig? builtOn, Func<bool> publish) =>
        view.TryGet() is not { } current
            ? publish()
            : builtOn is not null && !GrantMoved(builtOn, current, pluginTypeId) && publish();

    public bool TryRegister(Guid instanceId, PluginConfig? builtOn, Func<bool> publish)
    {
        if (view.TryGet() is not { } current)
            return publish();
        if (builtOn is null)
            return false;

        var built = builtOn.Instances.KeyState(instanceId);
        return built.Equals(current.Instances.KeyState(instanceId)) && !GrantMoved(builtOn, current, built.PluginTypeId) && publish();
    }

    public IPluginDispatchView OpenDispatch() => new View(view.TryGet());

    private static bool GrantMoved(PluginConfig builtOn, PluginConfig current, string pluginTypeId) =>
        !ReferenceEquals(builtOn.Grants.KeyState(pluginTypeId), current.Grants.KeyState(pluginTypeId));

    internal static bool SameType(string left, string right) =>
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private sealed class View(PluginConfig? config) : IPluginDispatchView
    {
        public bool Admits(Guid instanceId, string pluginTypeId, long? runningConfigRevision) =>
            config is not null
            && config.Instances.Rows.TryGetValue(instanceId, out var row) && row.IsEnabled
            && runningConfigRevision is { } running && running >= row.ConfigRevision && SameType(row.PluginTypeId, pluginTypeId);

        public bool GrantIsCurrent<TState>(Guid repositoryId, string pluginTypeId, TState held, Func<TState, StoredGrant?, bool> matches) =>
            config is null || matches(held, config.Grants.Lookup(repositoryId, pluginTypeId));
    }
}
