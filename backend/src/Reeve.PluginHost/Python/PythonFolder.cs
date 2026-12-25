using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Python;

namespace Reeve.PluginHost.Python;

internal sealed partial class PythonFolder(string path, ILogger logger)
{
    public string HomeOf(PythonBuild build) => Path.Combine(path, build.Name);

    public string NewWorkDirectory() => Path.Combine(path, Path.GetRandomFileName());

    public PythonBuild? Newest(PythonChoice choice) =>
        Directories()
            .Select(static directory => PythonBuild.Parse(Path.GetFileName(directory)))
            .OfType<PythonBuild>()
            .Where(build => choice.Accepts(build.Version))
            .MaxBy(static build => build.Age);

    public void KeepOnly(PythonBuild? kept)
    {
        foreach (var directory in Directories().Where(directory => Path.GetFileName(directory) != kept?.Name))
        {
            Delete(directory);
        }
    }

    public void Clear() => Delete(path);

    public void Delete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogNotDeleted(logger, directory, exception.Message);
        }
    }

    private string[] Directories() => Directory.Exists(path) ? Directory.GetDirectories(path) : [];

    [LoggerMessage(Level = LogLevel.Warning, Message = "'{Directory}' is not needed any more and cannot be deleted, so it still takes up space. The next start of the pool tries again. {Reason}")]
    private static partial void LogNotDeleted(ILogger logger, string directory, string reason);
}
