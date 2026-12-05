namespace Reeve.Tests.Shared;

internal sealed class ProbeFile : IDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly string directory = Directory.CreateTempSubdirectory("pool-probe-").FullName;

    public ProbeFile() => Path = System.IO.Path.Combine(directory, "probe.txt");

    public string Path { get; }

    public IReadOnlyList<string> Lines()
    {
        try
        {
            using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }

    public async Task WaitForLineAsync(string line, int count = 1)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(directory) { NotifyFilter = NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.FileName };
        void Check()
        {
            if (Lines().Count(candidate => candidate == line) >= count)
            {
                reached.TrySetResult();
            }
        }

        watcher.Changed += (_, _) => Check();
        watcher.Created += (_, _) => Check();
        watcher.Error += (_, _) => Check();
        watcher.EnableRaisingEvents = true;
        Check();
        await reached.Task.WaitAsync(HangGuard);
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
