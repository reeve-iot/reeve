using Microsoft.Extensions.Logging;
using Reeve.Application.Common;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginInstalledArtifactDeleter
{
    int TryDeleteInstalledArtifact(string pluginTypeId);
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
        return UnderBaseDirectory(string.IsNullOrWhiteSpace(custom) ? "plugins" : custom);
    }

    internal static string? ResolveDevelopmentDirectory(PluginsOptions options) =>
        string.IsNullOrWhiteSpace(options.PluginsDirectory) ? null : UnderBaseDirectory(options.PluginsDirectory);

    private static string UnderBaseDirectory(string directory) =>
        Path.IsPathRooted(directory) ? directory : Path.Combine(AppContext.BaseDirectory, directory);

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
}
