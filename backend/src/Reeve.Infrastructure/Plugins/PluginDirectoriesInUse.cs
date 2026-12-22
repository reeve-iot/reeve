using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginDirectoriesInUse(
    IPluginInstanceManager instances,
    PluginRegistry registry,
    PooledPartsRegistrar parts,
    IEnumerable<IOpenScopePaths> scopes)
{
    public IReadOnlySet<string> Snapshot()
    {
        var directories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var assemblyPath in AssemblyPaths())
        {
            if (string.IsNullOrWhiteSpace(assemblyPath))
            {
                continue;
            }

            if (Path.GetDirectoryName(Path.GetFullPath(assemblyPath)) is { } directory)
            {
                directories.Add(Path.TrimEndingDirectorySeparator(directory));
            }
        }

        return directories;
    }

    private IEnumerable<string> AssemblyPaths() =>
        instances.GetLoadedAssemblyPaths()
            .Concat(registry.GetAll().OfType<PooledPluginFactory>().Select(factory => factory.AssemblyPath).OfType<string>())
            .Concat(parts.CurrentAssemblyPaths())
            .Concat(scopes.SelectMany(source => source.OpenAssemblyPaths()));
}
