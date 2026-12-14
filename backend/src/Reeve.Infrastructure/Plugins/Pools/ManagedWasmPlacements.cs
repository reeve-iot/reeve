using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Plugins.Pools;

internal static class ManagedWasmPlacements
{
    public static void Refuse(PoolsConfig config, IEnumerable<(string PluginTypeId, string? ManifestJson)> installations)
    {
        var wasm = installations
            .Where(installation => installation.ManifestJson is { } json && PluginReleaseManifest.IsWasm(json))
            .Select(installation => PluginTypeState.Fold(installation.PluginTypeId))
            .ToHashSet(StringComparer.Ordinal);
        if (wasm.Count == 0)
        {
            return;
        }

        var placed = config.Pools
            .SelectMany(pool => pool.Types.Select(type => (Type: type, PoolId: pool.Id)))
            .Where(item => wasm.Contains(PluginTypeState.Fold(item.Type)))
            .OrderBy(item => item.Type, StringComparer.Ordinal)
            .ToList();
        if (placed.Count > 0)
        {
            throw new ManagedPoolsRefusedException(
                $"Managed:Pools lists the WASM plugin types {string.Join(", ", placed.Select(item => $"{item.Type} (pool '{item.PoolId}')"))}. "
                + "A WASM plugin runs in the backend and in no pool. Remove those types from Managed:Pools and start again.");
        }
    }
}
