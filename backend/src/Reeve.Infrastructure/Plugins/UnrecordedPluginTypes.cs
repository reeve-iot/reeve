using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins;

internal static class UnrecordedPluginTypes
{
    internal static string? RefusalRoot(PluginsOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.CustomPluginsDirectory))
        {
            return null;
        }

        return PluginOrphanArtifactBootReporter.ResolveReportableInstallRoot(options);
    }

    internal static bool IsUnder(string refusalRoot, InstalledPluginManifest manifest) =>
        PluginOrphanArtifactBootReporter.RootsOverlap(refusalRoot, manifest.DirectoryPath)
        && !PluginOrphanArtifactBootReporter.NormalizeRoot(manifest.DirectoryPath)
            .Equals(PluginOrphanArtifactBootReporter.NormalizeRoot(refusalRoot), StringComparison.Ordinal);

    internal static Guid? RepositoryOf(string refusalRoot, string versionDirectory)
    {
        var repositoryDirectory = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(versionDirectory)));
        if (repositoryDirectory is null
            || !Guid.TryParse(Path.GetFileName(repositoryDirectory), out var repositoryId)
            || !string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(repositoryDirectory) ?? string.Empty),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(refusalRoot)),
                StringComparison.Ordinal))
        {
            return null;
        }

        return repositoryId;
    }

    internal static int Remove(
        string pluginTypeId,
        IEnumerable<InstalledPluginManifest> directories,
        string refusalRoot,
        ILogger logger)
    {
        var removed = 0;
        foreach (var manifest in directories)
        {
            try
            {
                if (!Directory.Exists(manifest.DirectoryPath))
                {
                    continue;
                }

                if (RepositoryOf(refusalRoot, manifest.DirectoryPath) is null)
                {
                    logger.LogWarning(
                        "'{Directory}' of '{PluginTypeId}' is not at root/repository/version, so it stays; it is not loaded.",
                        manifest.DirectoryPath, pluginTypeId);
                    continue;
                }

                Directory.Delete(manifest.DirectoryPath, recursive: true);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex,
                    "Could not remove '{Directory}' of '{PluginTypeId}', which has no install record; it is not loaded.",
                    manifest.DirectoryPath, pluginTypeId);
            }
        }

        return removed;
    }
}
