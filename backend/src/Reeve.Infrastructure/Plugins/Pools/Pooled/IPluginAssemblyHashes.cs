namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public interface IPluginAssemblyHashes
{
    ValueTask<string> OfAsync(string assemblyPath, CancellationToken cancellationToken);
}
