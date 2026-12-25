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
        return $"No pool has a Python this version runs on. {Advice(plugin.Needed, "a pool")}";
    }

    private static string Refusal(PythonPlugin plugin, string poolId, string offered) =>
        $"The plugin '{plugin.PluginTypeId}' {plugin.Version} runs on {(plugin.Needed.Minimum is null ? Listed(plugin.Needed.Versions, "and") : plugin.Needed)}. The pool '{poolId}' {offered}. "
        + Advice(plugin.Needed, "the pool, or run the plugin in a pool that has it");

    private static string Advice(PythonRequirement needed, string where)
    {
        var offered = PythonChoice.All.Select(static choice => choice.Minor).OfType<Version>().Where(needed.Includes).Distinct().Order().ToList();
        return offered.Count > 0 ? $"Choose {Listed(offered, "or")} in the settings of {where}."
            : needed.Minimum is null ? "This Reeve offers no such Python, so this version of the plugin cannot run here."
            : "No setting of a pool names such a Python. Latest installs it at the first start of the pool after its release.";
    }

    private static string Listed(IReadOnlyList<Version> versions, string joint) =>
        versions.Count > 1
            ? $"Python {string.Join(", ", versions.SkipLast(1))} {joint} {versions[^1]}"
            : $"Python {versions[0]}";
}
