using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Plugins;

internal sealed record DevelopmentBuild(InstalledPluginManifest Manifest, DateTime BuiltUtc);

internal sealed class PluginDevelopmentDirectory(IOptions<PluginsOptions> options, ILogger<PluginDevelopmentDirectory> logger)
{
    private static readonly IComparer<string?> ByVersion = Comparer<string?>.Create((left, right) =>
        AutoUpdateMatcher.TryParse(left, out var first) && AutoUpdateMatcher.TryParse(right, out var second)
            ? AutoUpdateMatcher.Compare(first, second)
            : string.CompareOrdinal(left, right));

    public IReadOnlyList<DevelopmentBuild> Read()
    {
        if (ResolveRoot(options.Value.PluginsDirectory) is not { } root)
            return [];

        return
        [
            .. InstalledPluginManifest.ScanDirectory(root, path => logger.LogWarning("The plugin manifest '{Path}' cannot be read; its development build is not offered.", path))
                .GroupBy(manifest => manifest.PluginTypeId, StringComparer.OrdinalIgnoreCase)
                .Select(ofType => ofType.MaxBy(manifest => manifest.Version, ByVersion)!)
                .Select(manifest => new DevelopmentBuild(manifest, BuiltUtcOf(manifest))),
        ];
    }

    private static string? ResolveRoot(string directory) =>
        string.IsNullOrWhiteSpace(directory) ? null
        : Path.IsPathRooted(directory) ? directory
        : Path.Combine(AppContext.BaseDirectory, directory);

    private static DateTime BuiltUtcOf(InstalledPluginManifest manifest) =>
        Directory.EnumerateFiles(manifest.DirectoryPath, manifest.Executable is null ? "*.dll" : "*", SearchOption.AllDirectories).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty().Max();
}
