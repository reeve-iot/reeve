using Reeve.PluginPackaging;

namespace Reeve.PluginHost.Protocol.Python;

public sealed record PythonPlugin(string PluginTypeId, string Version, PythonRequirement Needed);

public static class PythonFit
{
    public static string? RefusalBySetting(PythonPlugin plugin, string poolId, PythonChoice? setting)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        return setting switch
        {
            null => Refusal(plugin, poolId, "has no Python"),
            { Minor: { } minor } => RefusalByVersion(plugin, poolId, minor),
            _ => plugin.Needed.Minimum is null ? Refusal(plugin, poolId, $"has {setting} and moves to each new Python by itself") : null,
        };
    }

    public static string? RefusalByVersion(PythonPlugin plugin, string poolId, Version version)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        return plugin.Needed.Includes(version) ? null : Refusal(plugin, poolId, $"has Python {version}");
    }

    public static string RefusalByEveryPool(PythonPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        return $"No pool has a Python this version runs on. Choose {Listed(plugin.Needed, "or")} in the settings of a pool.";
    }

    private static string Refusal(PythonPlugin plugin, string poolId, string offered) =>
        $"The plugin '{plugin.PluginTypeId}' {plugin.Version} runs on {Listed(plugin.Needed, "and")}. The pool '{poolId}' {offered}. "
        + $"Choose {Listed(plugin.Needed, "or")} in the settings of the pool, or run the plugin in a pool that has it.";

    private static string Listed(PythonRequirement needed, string joint) =>
        needed.Versions.Count > 1
            ? $"Python {string.Join(", ", needed.Versions.SkipLast(1))} {joint} {needed.Versions[^1]}"
            : needed.ToString();
}
