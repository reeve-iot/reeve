using System.Text.Json;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class FixedHeldPool(string? held) : IPoolHostRule
{
    public bool SingleCopy(string poolId) => held == poolId;

    public bool Holds(string poolId) => held == poolId;

    public string? PoolOf(string pluginTypeId) => held;
}

internal sealed class RecordingPoolTypeForward : IPoolTypeForward
{
    private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];

    private readonly List<(PoolTypeForwardDestination Destination, string Operation, JsonElement Body, TimeSpan Deadline)> sent = [];

    public IReadOnlyList<(PoolTypeForwardDestination Destination, string Operation, JsonElement Body, TimeSpan Deadline)> Sent
    {
        get
        {
            lock (waiting)
            {
                return [.. sent];
            }
        }
    }

    public Task WhenSentAsync(int count)
    {
        lock (waiting)
        {
            if (sent.Count >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((count, signal));
            return signal.Task;
        }
    }

    public Func<PoolTypeForwardDestination, string, JsonElement, CancellationToken, Task<JsonElement>> Answer { get; set; } =
        (_, _, _, _) => Task.FromException<JsonElement>(new InvalidOperationException("The forward double has no answer."));

    public Task<JsonElement> ForwardAsync(
        PoolTypeForwardDestination destination, string operation, JsonElement body, TimeSpan deadline, CancellationToken cancellationToken)
    {
        lock (waiting)
        {
            sent.Add((destination, operation, body, deadline));
            foreach (var entry in waiting.Where(entry => sent.Count >= entry.Count).ToList())
            {
                waiting.Remove(entry);
                entry.Signal.TrySetResult();
            }
        }

        return Answer(destination, operation, body, cancellationToken);
    }

    public void Fails(Exception exception) => Answer = (_, _, _, _) => Task.FromException<JsonElement>(exception);
}
