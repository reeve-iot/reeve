using System.Collections.Concurrent;

namespace Reeve.PluginHost.Native;

internal static class HandleTable
{
    private static long last;

    public static nint Next() => (nint)Interlocked.Increment(ref last);
}

internal sealed class HandleTable<T>
    where T : class
{
    private readonly ConcurrentDictionary<nint, T> open = new();

    public nint Add(T value)
    {
        var handle = HandleTable.Next();
        open[handle] = value;
        return handle;
    }

    public T? Find(nint handle) => open.GetValueOrDefault(handle);

    public T? Take(nint handle) => open.TryRemove(handle, out var value) ? value : null;
}
