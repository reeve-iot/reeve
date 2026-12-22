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
            && pooled.AssemblyPath is { } pooledPath && SamePath(pooledPath, assemblyPath))
        {
            return new PooledTypeSelection.Selected(pooled, registered.Version);
        }

        if (catalogue.ReadOwning(assemblyPath) is not { } manifest)
        {
            return new PooledTypeSelection.Refused(
                NativePluginRefusals.ManifestMissing,
                NativePluginRefusals.ManifestNotFoundProblem(Path.GetFileName(assemblyPath)),
                RepeatsOnBoot: false);
        }

        return catalogue.Read(manifest) switch
        {
            NativeEntryReading.Refused refused => new PooledTypeSelection.Refused(refused.Refusal.Code, refused.Refusal.Problem, refused.Refusal.RepeatsOnBoot)
            {
                UpgradeHostCures = refused.Refusal.UpgradeHostCures,
            },
            NativeEntryReading.Found { Entry.Declared.Factory: null } found => new PooledTypeSelection.Refused(
                NativePluginRefusals.NoFactoryDeclared,
                NativePluginRefusals.NoFactoryDeclaredProblem(found.Entry.PluginTypeId, found.Entry.Version),
                RepeatsOnBoot: true),
            NativeEntryReading.Found found when catalogue.VerifyForStart(manifest, found.Entry) is { } rejection =>
                new PooledTypeSelection.Refused(rejection.Code, rejection.Problem, rejection.RepeatsOnBoot)
                {
                    UpgradeHostCures = rejection.UpgradeHostCures,
                },
            NativeEntryReading.Found found => new PooledTypeSelection.Selected(factories.Create(found.Entry), found.Entry.Version),
            _ => throw new InvalidOperationException("A native manifest has a catalogue reading."),
        };
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left), Path.GetFullPath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
