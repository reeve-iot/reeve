using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins;

public sealed class PluginOrphanArtifactBootReporter(
    IPluginInstallationRecords installationRecords,
    IOptions<PluginsOptions> pluginsOptions,
    ILogger<PluginOrphanArtifactBootReporter> logger)
{
    private readonly PluginsOptions _options = pluginsOptions.Value;

    public async Task<int> ReportAsync(CancellationToken cancellationToken)
    {
        var installRoot = ResolveReportableInstallRoot(_options);
        if (installRoot is null)
        {
            return 0;
        }

        HashSet<string> installedTypeIds;
        try
        {
            installedTypeIds = InstalledTypeIds(
                await installationRecords.ReadAllAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            logger.LogError(
                ex,
                "Plugin orphan report: could not read the installed-plugin records; reporting NOTHING this boot. "
                + "An unreadable table is indistinguishable from an empty one, and treating them alike would name "
                + "every installed plugin artifact on this replica.");
            return 0;
        }

        return ReportRoot(installRoot, installedTypeIds);
    }

    internal static string? ResolveReportableInstallRoot(PluginsOptions options)
    {
        var installRoot = NormalizeRoot(PluginRepositoryService.ResolveInstallRoot(options));

        var bundledRoot = NormalizeRoot(PluginRepositoryService.ResolveLoadRoots(options)[0]);
        if (RootsOverlap(installRoot, bundledRoot))
        {
            return null;
        }

        return Directory.Exists(installRoot) ? installRoot : null;
    }

    internal static string NormalizeRoot(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static bool RootsOverlap(string first, string second) =>
        IsSameOrNested(first, second) || IsSameOrNested(second, first);

    private static bool IsSameOrNested(string rootPath, string candidatePath)
    {
        var root = NormalizeRoot(rootPath);
        var candidate = NormalizeRoot(candidatePath);
        var relative = Path.GetRelativePath(root, candidate);
        return relative == "."
            || (!Path.IsPathRooted(relative)
                && relative != ".."
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal));
    }

    internal static HashSet<string> InstalledTypeIds(IEnumerable<PluginInstallation> installations) =>
        installations
            .Select(installation => installation.PluginTypeId.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private int ReportRoot(string installRoot, HashSet<string> installedTypeIds)
    {
        var reported = 0;
        foreach (var manifest in InstalledPluginManifest.ScanInstallRoot(
            installRoot,
            invalidManifestPath => logger.LogWarning(
                "Plugin orphan report: ignoring malformed plugin manifest at '{Path}'; it declares no type to match "
                + "against the installed records.",
                invalidManifestPath)))
        {
            var typeId = manifest.PluginTypeId.Trim();
            if (installedTypeIds.Contains(typeId))
            {
                continue;
            }

            reported++;
            logger.LogWarning(
                "Plugin orphan report: on-disk artifact directory '{Dir}' declares plugin type '{PluginTypeId}', "
                + "which no installation record accounts for. Nothing was deleted, and nothing should be until the "
                + "artifact is shown to be unused: a live household runs plugin types whose only surviving record "
                + "lives outside the installation table.",
                manifest.DirectoryPath, typeId);
        }

        if (reported == 0)
        {
            logger.LogInformation(
                "Plugin orphan report: every on-disk plugin artifact in the install root is accounted for by an "
                + "installation record.");
        }

        return reported;
    }
}
