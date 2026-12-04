namespace PoolLeasePlugin;

internal static class FileSignals
{
    public static Task WaitForFileAsync(string path, CancellationToken cancellationToken) =>
        WaitUntilAsync<bool>(path, () => File.Exists(path) ? true : null, cancellationToken);

    public static Task<long> WaitForCounterAboveAsync(string path, long seen, CancellationToken cancellationToken) =>
        WaitUntilAsync<long>(path, () => ReadCounter(path) is var current && current > seen ? current : null, cancellationToken);

    private static long ReadCounter(string path)
    {
        try
        {
            return long.Parse(File.ReadAllText(path).Trim());
        }
        catch (FileNotFoundException)
        {
            return 0;
        }
    }

    private static async Task<T> WaitUntilAsync<T>(string path, Func<T?> check, CancellationToken cancellationToken)
        where T : struct
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        watcher.Created += (_, _) => changed.TrySetResult();
        watcher.Changed += (_, _) => changed.TrySetResult();
        watcher.Renamed += (_, _) => changed.TrySetResult();
        watcher.Error += (_, _) => changed.TrySetResult();
        watcher.EnableRaisingEvents = true;
        while (true)
        {
            if (check() is { } found)
            {
                return found;
            }

            await changed.Task.WaitAsync(cancellationToken);
            changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
