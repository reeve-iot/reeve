using System.Collections.Concurrent;

namespace Reeve.PluginHost.Native;

internal sealed class HostState : IAsyncDisposable
{
    private readonly ConcurrentDictionary<Type, Lazy<object>> kept = new();

    public T Of<T>()
        where T : class, new() =>
        (T)kept.GetOrAdd(typeof(T), _ => new Lazy<object>(() => new T())).Value;

    public async ValueTask DisposeAsync()
    {
        foreach (var value in kept.Values.Select(entry => entry.Value))
        {
            switch (value)
            {
                case IAsyncDisposable asynchronous:
                    await asynchronous.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable synchronous:
                    synchronous.Dispose();
                    break;
            }
        }
    }
}
