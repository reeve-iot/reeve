using Reeve.Infrastructure.Plugins.Catalogue;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledPluginTypes(
    PluginRegistry registry,
    NativePluginCatalogue catalogue,
    PooledPluginFactories factories) : IPooledPluginTypes
{
    public PooledTypeSelection FactoryAt(string pluginTypeId, string assemblyPath)
    {
        if (registry.FindRegistered(pluginTypeId) is { Factory: PooledPluginFactory pooled } registered
            && SamePath(pooled.AssemblyPath, assemblyPath))
        {
            return new PooledTypeSelection.Selected(pooled, registered.Version);
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(assemblyPath))!;
        if (InstalledPluginManifest.TryRead(directory) is not { } manifest)
        {
            return new PooledTypeSelection.Refused(
                NativePluginRefusals.ManifestMissing,
                NativePluginRefusals.ManifestMissingProblem(Path.GetFileName(assemblyPath)));
        }

        return catalogue.Read(manifest) switch
        {
            NativeEntryReading.Refused refused => new PooledTypeSelection.Refused(refused.Refusal.Code, refused.Refusal.Problem),
            NativeEntryReading.Found { Entry.Declared.Factory: null } found => new PooledTypeSelection.Refused(
                NativePluginRefusals.NoFactoryDeclared,
                NativePluginRefusals.NoFactoryDeclaredProblem(found.Entry.PluginTypeId, found.Entry.Version)),
            NativeEntryReading.Found found => new PooledTypeSelection.Selected(factories.Create(found.Entry), found.Entry.Version),
            _ => throw new InvalidOperationException("A native manifest has a catalogue reading."),
        };
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left), Path.GetFullPath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
