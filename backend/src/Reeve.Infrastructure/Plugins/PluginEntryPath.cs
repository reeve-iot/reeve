using Reeve.Application.Plugins;
using Reeve.Application.Versioning;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginEntryPath
{
    public static bool TryIn(string manifestJson, string directory, IHostRuntimeVersion hostRuntime, out string path)
    {
        path = PluginEntryResolver.ResolveManifest(manifestJson, hostRuntime, directory).Entry is PluginEntry.Resolved resolved
            ? resolved.EntryPath
            : string.Empty;
        return path.Length > 0;
    }

    public static string In(string manifestJson, string directory, IHostRuntimeVersion hostRuntime) =>
        TryIn(manifestJson, directory, hostRuntime, out var path)
            ? path
            : throw new PluginInstallFailedException(PluginRepositoryService.InvalidManifestCode, "The plugin manifest names no usable entry.");
}
