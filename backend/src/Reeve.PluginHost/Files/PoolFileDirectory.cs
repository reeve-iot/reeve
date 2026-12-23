using System.Security.Cryptography;
using System.Text;

namespace Reeve.PluginHost.Files;

internal sealed class PoolFileDirectoryException(string message) : Exception(message);

internal sealed class PoolFileDirectory
{
    public const string FolderName = "reeve-pool-files";

    private const string HomesPrefix = "reeve-native-";

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private PoolFileDirectory(string folder, string path)
    {
        Folder = folder;
        Path = path;
        PluginHomes = System.IO.Path.Combine(System.IO.Path.GetTempPath(), HomesPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..8]);
    }

    public string Path { get; }

    public string PluginHomes { get; }

    private string Folder { get; }

    public static PoolFileDirectory Resolve(string poolId, string baseDirectory)
    {
        var folder = System.IO.Path.Combine(System.IO.Path.GetFullPath(baseDirectory), FolderName);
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

            Directory.CreateDirectory(Folder);
            Empty(Path);
            Empty(PluginHomes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PoolFileDirectoryException($"The files directory '{Path}' of this pool or the directory '{PluginHomes}' of its native plugins cannot be prepared ({exception.GetType().Name}). Make {PoolConnectSettings.FilesDirectoryVariable} and TMPDIR directories this process may empty and write to.");
        }
    }

    public static void CreateForOwner(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, OwnerOnly);
        }
    }

    private static void Empty(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }

        CreateForOwner(path);
    }

    private static bool IsLink(string path) => new DirectoryInfo(path).LinkTarget is not null;
}
