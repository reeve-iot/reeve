namespace Reeve.PluginHost.Files;

internal sealed class PoolFileDirectoryException(string message) : Exception(message);

internal sealed class PoolFileDirectory
{
    public const string FolderName = "reeve-pool-files";

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private PoolFileDirectory(string folder, string path)
    {
        Folder = folder;
        Path = path;
    }

    public string Path { get; }

    private string Folder { get; }

    public static PoolFileDirectory Resolve(string poolId, string? baseDirectory)
    {
        var folder = System.IO.Path.Combine(System.IO.Path.GetFullPath(baseDirectory ?? System.IO.Path.GetTempPath()), FolderName);
        return new PoolFileDirectory(folder, System.IO.Path.Combine(folder, poolId));
    }

    public void Prepare()
    {
        try
        {
            if (IsLink(Folder) || IsLink(Path))
            {
                throw new PoolFileDirectoryException($"The files directory '{Path}' of this pool, or the folder '{FolderName}' that holds it, is a link. Replace the link with a directory or set {PoolConnectSettings.FilesDirectoryVariable} to another directory.");
            }

            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }

            Directory.CreateDirectory(Folder);
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(Path);
            }
            else
            {
                Directory.CreateDirectory(Path, OwnerOnly);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PoolFileDirectoryException($"The files directory '{Path}' of this pool cannot be prepared ({exception.GetType().Name}). Make {PoolConnectSettings.FilesDirectoryVariable} a directory this process may empty and write to.");
        }
    }

    private static bool IsLink(string path) => new DirectoryInfo(path).LinkTarget is not null;
}
