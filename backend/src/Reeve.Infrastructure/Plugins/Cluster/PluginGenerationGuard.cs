using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginGenerationGuard
{
    PluginConfig? BeginBuild();

    bool TryRegister(Guid instanceId, PluginConfig? builtOn, Func<bool> publish);

    bool TryArm(string pluginTypeId, PluginConfig? builtOn, Func<bool> publish);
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

    private static bool GrantMoved(PluginConfig builtOn, PluginConfig current, string pluginTypeId) =>
        !ReferenceEquals(builtOn.Grants.KeyState(pluginTypeId), current.Grants.KeyState(pluginTypeId));
}
