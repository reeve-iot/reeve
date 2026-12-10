using Microsoft.Extensions.Logging;
using Reeve.Application.Common;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginInstalledArtifactDeleter
{
    int TryDeleteInstalledArtifact(string pluginTypeId);

    int TryDeleteInstalledArtifactsBefore(string pluginTypeId, DateTimeOffset artifactAgeCutoffUtc);
}

internal static partial class PluginInstalledArtifacts
{
    internal static int TryDeleteInstalledArtifact(PluginsOptions options, string pluginTypeId, ILogger logger) =>
        TryDeleteInstalledArtifactsByType(
            options,
            pluginTypeId,
            (dir, ex) =>
            {
                if (ex is null)
                {
                    if (logger.IsEnabled(LogLevel.Information))
                    {
                        var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
                        LogPluginUninstallDeletedDiskArtifact(logger, dir, loggedPluginTypeId);
                    }
                }
                else
                    logger.LogWarning(
                        ex,
                        "Plugin uninstall: failed to delete on-disk artifact directory '{Dir}' for plugin type '{PluginTypeId}'; a boot rescan/reconcile may re-register it until the directory is removed.",
                        dir, LogValue.Safe(pluginTypeId));
            });

    internal static int TryDeleteInstalledArtifactsBefore(
        PluginsOptions options, string pluginTypeId, DateTimeOffset artifactAgeCutoffUtc,
        ILogger? logger = null)
    {
        var root = PluginOrphanArtifactBootReporter.NormalizeRoot(ResolveInstallRoot(options));
        var bundledRoot = PluginOrphanArtifactBootReporter.NormalizeRoot(ResolveLoadRoots(options)[0]);
        if (PluginOrphanArtifactBootReporter.RootsOverlap(root, bundledRoot))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Information))
            {
                var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
                LogUninstallSweepRootsOverlap(logger, root, bundledRoot, loggedPluginTypeId);
            }

            return -1;
        }

        var matching = InstalledPluginManifest.ScanInstallRoot(root)
            .Where(manifest => string.Equals(manifest.PluginTypeId.Trim(), pluginTypeId.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var tooNew = matching.FirstOrDefault(manifest => Directory.Exists(manifest.DirectoryPath)
            && LatestArtifactPathWriteUtc(manifest) > artifactAgeCutoffUtc.UtcDateTime);
        if (tooNew is not null)
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Information))
            {
                var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
                LogUninstallSweepArtifactTooNew(logger, tooNew.DirectoryPath, loggedPluginTypeId, artifactAgeCutoffUtc);
            }

            return -1;
        }

        var deleted = 0;
        foreach (var manifest in matching.Where(manifest => Directory.Exists(manifest.DirectoryPath)))
        {
            DeleteSweptArtifact(manifest.DirectoryPath, pluginTypeId, logger);
            deleted++;
        }

        return deleted;
    }

    private static void DeleteSweptArtifact(string directoryPath, string pluginTypeId, ILogger? logger)
    {
        try
        {
            Directory.Delete(directoryPath, recursive: true);
            if (logger is not null && logger.IsEnabled(LogLevel.Information))
            {
                var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
                LogPluginUninstallDeletedDiskArtifact(logger, directoryPath, loggedPluginTypeId);
            }
        }
        catch (Exception ex)
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Warning))
            {
                var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
                LogPluginUninstallDeleteDiskArtifactFailed(logger, ex, directoryPath, loggedPluginTypeId);
            }

            throw;
        }
    }

    private static DateTime LatestArtifactPathWriteUtc(InstalledPluginManifest manifest)
    {
        var directoryTime = Directory.GetLastWriteTimeUtc(manifest.DirectoryPath);
        var manifestPath = Path.Combine(manifest.DirectoryPath, InstalledPluginManifest.FileName);
        var manifestTime = File.Exists(manifestPath) ? File.GetLastWriteTimeUtc(manifestPath) : DateTime.MinValue;
        return directoryTime > manifestTime ? directoryTime : manifestTime;
    }

    internal static int TryDeleteInstalledArtifactsByType(
        PluginsOptions options, string pluginTypeId, Action<string, Exception?>? onResult)
    {
        if (string.IsNullOrWhiteSpace(pluginTypeId))
            return 0;

        var wanted = pluginTypeId.Trim();

        var root = Path.GetFullPath(ResolveInstallRoot(options));

        var deleted = 0;
        foreach (var manifest in InstalledPluginManifest.ScanInstallRoot(root))
        {
            if (!string.Equals(manifest.PluginTypeId.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                if (Directory.Exists(manifest.DirectoryPath))
                {
                    Directory.Delete(manifest.DirectoryPath, recursive: true);
                    deleted++;
                    onResult?.Invoke(manifest.DirectoryPath, null);
                }
            }
            catch (Exception ex)
            {
                onResult?.Invoke(manifest.DirectoryPath, ex);
            }
        }

        return deleted;
    }

    public static string ResolveInstallRoot(PluginsOptions options)
    {
        var custom = options.CustomPluginsDirectory;
        var configured = !string.IsNullOrWhiteSpace(custom)
            ? custom
            : (string.IsNullOrWhiteSpace(options.PluginsDirectory) ? "plugins" : options.PluginsDirectory);

        return Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(AppContext.BaseDirectory, configured);
    }

    public static IReadOnlyList<string> ResolveLoadRoots(PluginsOptions options)
    {
        static string Resolve(string dir) => Path.IsPathRooted(dir)
            ? dir
            : Path.Combine(AppContext.BaseDirectory, dir);

        var bundled = string.IsNullOrWhiteSpace(options.PluginsDirectory) ? "plugins" : options.PluginsDirectory;
        var roots = new List<string> { Resolve(bundled) };
        if (!string.IsNullOrWhiteSpace(options.CustomPluginsDirectory))
            roots.Add(Resolve(options.CustomPluginsDirectory));
        return roots;
    }

    internal static void TrySetRestrictivePosixPermissions(string directory, ILogger logger)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            var parent = Directory.GetParent(directory)?.FullName;
            if (parent != null && Directory.Exists(parent))
            {
                File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception ex)
        {
            LogRestrictivePermissionsFailed(logger, ex, directory);
        }
    }

    internal static void TryDelete(string path, ILogger logger)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            LogCleanupDeleteFailed(logger, ex, path);
        }
    }

    internal static void TryClose(Stream stream, ILogger logger)
    {
        try
        {
            stream.Close();
        }
        catch (Exception ex)
        {
            LogCleanupCloseFailed(logger, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin install: the permissions of '{Directory}' could not be restricted to the owner; the plugin directory may be more open than intended.")]
    private static partial void LogRestrictivePermissionsFailed(ILogger logger, Exception exception, string directory);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin install cleanup: the file '{Path}' could not be deleted.")]
    private static partial void LogCleanupDeleteFailed(ILogger logger, Exception exception, string path);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin install cleanup: the download stream could not be closed.")]
    private static partial void LogCleanupCloseFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin uninstall: deleted on-disk artifact directory '{Dir}' for evicted plugin type '{PluginTypeId}'.")]
    private static partial void LogPluginUninstallDeletedDiskArtifact(ILogger logger, string dir, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin uninstall sweep: install root '{InstallRoot}' overlaps bundled root '{BundledRoot}'; preserving artifacts for '{PluginTypeId}'.")]
    private static partial void LogUninstallSweepRootsOverlap(ILogger logger, string installRoot, string bundledRoot, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin uninstall sweep: preserving '{Directory}' for '{PluginTypeId}' because its artifact timestamp is newer than the uninstall safety cutoff '{CutoffUtc}'.")]
    private static partial void LogUninstallSweepArtifactTooNew(ILogger logger, string directory, string pluginTypeId, DateTimeOffset cutoffUtc);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin uninstall: failed to delete on-disk artifact directory '{Dir}' for plugin type '{PluginTypeId}'.")]
    private static partial void LogPluginUninstallDeleteDiskArtifactFailed(ILogger logger, Exception exception, string dir, string pluginTypeId);
}
