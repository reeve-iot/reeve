using System.Collections.Concurrent;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

internal sealed class SharedMutexes(string tableName) : IClusterMutexProvider, IAsyncDisposable
{
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, object>> Tables = new();

    private readonly ConcurrentDictionary<string, object> table = Tables.GetOrAdd(tableName, _ => new());
    private readonly ConcurrentBag<Held> held = [];

    public Task<IClusterMutex?> TryAcquireAsync(string key, CancellationToken cancellationToken = default)
    {
        var owner = new object();
        if (!table.TryAdd(key, owner))
        {
            return Task.FromResult<IClusterMutex?>(null);
        }

        var mutex = new Held(table, key, owner);
        held.Add(mutex);
        return Task.FromResult<IClusterMutex?>(mutex);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var mutex in held)
        {
            await mutex.DisposeAsync();
        }
    }

    private sealed class Held(ConcurrentDictionary<string, object> table, string key, object owner) : IClusterMutex
    {
        private readonly CancellationTokenSource lost = new();
        private TimeSpan remaining = TimeSpan.FromSeconds(27);

        public string Key { get; } = key;

        public string Token => "shared";

        public CancellationToken Lost => lost.Token;

        public TimeSpan RemainingValidity
        {
            get => lost.IsCancellationRequested ? TimeSpan.Zero : remaining;
            set => remaining = value;
        }

        public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(!lost.IsCancellationRequested);

        public ValueTask DisposeAsync()
        {
            table.TryRemove(new KeyValuePair<string, object>(Key, owner));
            lost.Cancel();
            return ValueTask.CompletedTask;
        }
    }
}
