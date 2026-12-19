using Reeve.Infrastructure.Plugins.Pools.Files;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Files;

internal sealed class RecordingFileLists(IPluginFileLists inner, TypePaths paths) : IPluginFileLists
{
    public ValueTask<PluginFileList> OfAsync(string assemblyPath, CancellationToken cancellationToken)
    {
        paths.Listing(assemblyPath);
        return inner.OfAsync(assemblyPath, cancellationToken);
    }
}
