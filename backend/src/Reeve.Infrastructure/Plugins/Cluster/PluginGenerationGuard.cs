using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginGenerationGuard
{
    PluginConfig? BeginBuild();

    bool TryArm(string pluginTypeId, PluginConfig? builtOn, Func<bool> publish);
}

internal sealed class PluginGenerationGuard(IConfigView<PluginConfig> view) : IPluginGenerationGuard
{
    public PluginConfig? BeginBuild() => view.TryGet();

    public bool TryArm(string pluginTypeId, PluginConfig? builtOn, Func<bool> publish) =>
        view.TryGet() is not { } current
            ? publish()
            : builtOn is not null && !GrantMoved(builtOn, current, pluginTypeId) && publish();

    private static bool GrantMoved(PluginConfig builtOn, PluginConfig current, string pluginTypeId) =>
        !ReferenceEquals(builtOn.Grants.KeyState(pluginTypeId), current.Grants.KeyState(pluginTypeId));
}
