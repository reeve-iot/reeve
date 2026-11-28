namespace Reeve.Infrastructure.Plugins;

public interface IPluginAssemblyChangeStore
{
    void SetPendingSha(string assemblyPath, string sha256Hex);

    string? GetPendingSha(string assemblyPath);

    void ClearPendingSha(string assemblyPath);

    IReadOnlyCollection<string> GetAllPendingPaths();
}
