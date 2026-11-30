using System.Collections.Concurrent;
using AwesomeAssertions;

namespace Reeve.Infrastructure.Tests.Plugins;

internal sealed class FeedRecorder<T>
{
    private static readonly TimeSpan ArrivalTimeout = TimeSpan.FromSeconds(30);
    private readonly ConcurrentQueue<T> _items = new();
    private readonly SemaphoreSlim _arrived = new(0);

    public FeedRecorder()
    {
        Handler = (item, _) =>
        {
            _items.Enqueue(item);
            _arrived.Release();
            return Task.CompletedTask;
        };
    }

    public Func<T, CancellationToken, Task> Handler { get; }

    public async Task<IReadOnlyList<T>> WaitForAsync(int count)
    {
        for (var i = 0; i < count; i++)
        {
            (await _arrived.WaitAsync(ArrivalTimeout)).Should().BeTrue($"snapshot {i + 1} of {count} should arrive");
        }

        return _items.ToArray();
    }
}
