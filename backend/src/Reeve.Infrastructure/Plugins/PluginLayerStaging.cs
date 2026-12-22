using Reeve.Application.Plugins;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginLayerStaging : IDisposable
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private PluginLayerStaging(string directory) => Directory = directory;

    public string Directory { get; }

    public static PluginLayerStaging Create(string root)
    {
        var directory = Path.Combine(root, "reeve-plugin-install-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (OperatingSystem.IsWindows())
                System.IO.Directory.CreateDirectory(directory);
            else
                System.IO.Directory.CreateDirectory(directory, OwnerOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PluginInstallFailedException(
                PluginInstallFailedException.PluginDirectoryNotWritableReason,
                $"The temporary directory '{root}' cannot be written on this replica: {ex.Message} "
                + "An install unpacks the plugin there, so it needs free space and has to be writable for the user the backend runs as.",
                ex);
        }

        return new PluginLayerStaging(directory);
    }

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
