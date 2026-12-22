using Reeve.Application.Plugins;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginLayerStaging : IDisposable
{
    public const string DirectoryName = ".staging";

    private static readonly TimeSpan StaleAfter = TimeSpan.FromDays(1);

    private static readonly char[] PathSeparators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    private PluginLayerStaging(string directory) => Directory = directory;

    public string Directory { get; }

    public static string ResolveRoot(PluginsOptions options) =>
        Path.Combine(Path.GetFullPath(PluginRepositoryService.ResolveInstallRoot(options)), DirectoryName);

    public static bool IsStaging(string root, string path) =>
        Path.GetRelativePath(root, path)
            .Split(PathSeparators)
            .Any(segment => string.Equals(segment, DirectoryName, StringComparison.Ordinal));

    public static PluginLayerStaging Create(string stagingRoot)
    {
        var directory = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
        CreateOrRefuse(stagingRoot, stagingRoot);
        Sweep(stagingRoot);
        CreateOrRefuse(stagingRoot, directory);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return new PluginLayerStaging(directory);
    }

    private static void CreateOrRefuse(string stagingRoot, string directory)
    {
        try
        {
            System.IO.Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PluginInstallFailedException(
                PluginInstallFailedException.PluginDirectoryNotWritableReason,
                $"The plugin folder '{Path.GetDirectoryName(stagingRoot)}' cannot be written on this replica: {ex.Message} "
                + "The folder needs a writable volume with free space. If none is mounted there: with the Helm chart, set persistence.plugins.enabled to true and persistence.plugins.mode to ephemeral or perReplica; "
                + "with Docker Compose, mount a volume the application user can write and name its folder in Plugins__CustomPluginsDirectory.",
                ex);
        }
    }

    public void Promote(string versionDirectory)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(versionDirectory))!);
        if (!System.IO.Directory.Exists(versionDirectory))
        {
            System.IO.Directory.Move(Directory, versionDirectory);
            return;
        }

        var aside = Directory + ".old";
        var moved = new List<(string From, string To)>();
        var placed = new List<string>();
        try
        {
            foreach (var file in FilesManifestFirst(versionDirectory))
            {
                var backup = Path.Combine(aside, Path.GetRelativePath(versionDirectory, file));
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Move(file, backup);
                moved.Add((file, backup));
            }

            var files = System.IO.Directory.EnumerateFiles(Directory, "*", SearchOption.AllDirectories)
                .Select(file => (Source: file, Relative: Path.GetRelativePath(Directory, file)))
                .OrderBy(file => string.Equals(file.Relative, InstalledPluginManifest.FileName, StringComparison.Ordinal) ? 1 : 0)
                .ToList();
            foreach (var (source, relative) in files)
            {
                var destination = Path.Combine(versionDirectory, relative);
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(source, destination);
                placed.Add(destination);
            }
        }
        catch (Exception failure)
        {
            try { Restore(moved, placed); }
            catch (AggregateException restoreFailure) { throw new AggregateException(failure, restoreFailure); }
            DeleteQuietly(aside);
            throw;
        }

        RemoveEmptyDirectories(versionDirectory);
        DeleteQuietly(aside);
    }

    private static void RemoveEmptyDirectories(string root)
    {
        try
        {
            foreach (var directory in System.IO.Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                         .OrderByDescending(path => path.Length).ToList())
                if (!System.IO.Directory.EnumerateFileSystemEntries(directory).Any())
                    System.IO.Directory.Delete(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static List<string> FilesManifestFirst(string versionDirectory) =>
        System.IO.Directory.EnumerateFiles(versionDirectory, "*", SearchOption.AllDirectories)
            .OrderBy(file => string.Equals(Path.GetRelativePath(versionDirectory, file), InstalledPluginManifest.FileName, StringComparison.Ordinal) ? 0 : 1)
            .ToList();

    internal static void Restore(IReadOnlyList<(string From, string To)> moved, IReadOnlyList<string> placed)
    {
        var failures = new List<Exception>();
        foreach (var file in placed)
            try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failures.Add(ex); }

        foreach (var (from, to) in moved.OrderBy(entry => Path.GetFileName(entry.From) == InstalledPluginManifest.FileName ? 1 : 0))
            try { File.Move(to, from, overwrite: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failures.Add(ex); }

        if (failures.Count > 0)
            throw new AggregateException("The previous files could not all be put back; the aside set was kept.", failures);
    }

    private static void DeleteQuietly(string directory)
    {
        try
        {
            if (System.IO.Directory.Exists(directory))
                System.IO.Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose() => DeleteQuietly(Directory);

    private static void Sweep(string stagingRoot)
    {
        try
        {
            foreach (var old in System.IO.Directory.EnumerateDirectories(stagingRoot))
                if (DateTime.UtcNow - System.IO.Directory.GetLastWriteTimeUtc(old) > StaleAfter)
                    System.IO.Directory.Delete(old, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
