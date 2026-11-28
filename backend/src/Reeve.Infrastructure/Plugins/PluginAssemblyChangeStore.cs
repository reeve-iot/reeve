using System.Collections.Concurrent;

namespace Reeve.Infrastructure.Plugins;

public sealed class PluginAssemblyChangeStore : IPluginAssemblyChangeStore
{
    private readonly ConcurrentDictionary<string, string> pendingShas = new(StringComparer.OrdinalIgnoreCase);

    public void SetPendingSha(string assemblyPath, string sha256Hex)
        => pendingShas[assemblyPath] = sha256Hex;

    public string? GetPendingSha(string assemblyPath)
        => pendingShas.TryGetValue(assemblyPath, out var sha) ? sha : null;

    public void ClearPendingSha(string assemblyPath)
        => pendingShas.TryRemove(assemblyPath, out _);

    public IReadOnlyCollection<string> GetAllPendingPaths()
        => pendingShas.Keys.ToList();
}
