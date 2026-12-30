using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed class MatterBridgeRequestLanes
{
    internal const int MaxWaiting = 32;

    private readonly Lock gate = new();
    private readonly Dictionary<string, Lane> lanes = new(StringComparer.OrdinalIgnoreCase);

    internal bool TryEnqueue(string key, Func<Task> request)
    {
        lock (gate)
        {
            if (lanes.TryGetValue(key, out var busy))
            {
                if (busy.Waiting.Count >= MaxWaiting) return false;
                busy.Waiting.Enqueue(request);
                return true;
            }

            var lane = new Lane();
            lane.Waiting.Enqueue(request);
            lanes.Add(key, lane);
            lane.Runner = UnflowedStart.Run(() => RunAsync(key, lane));
            return true;
        }
    }

    internal async Task WaitForIdleForTestAsync()
    {
        while (Runners() is { Length: > 0 } running)
        {
            await Task.WhenAll(running).ConfigureAwait(false);
        }
    }

    private Task[] Runners()
    {
        lock (gate) return lanes.Values.Select(lane => lane.Runner).ToArray();
    }

    private async Task RunAsync(string key, Lane lane)
    {
        while (NextOrClose(key, lane) is { } request)
        {
            await request().ConfigureAwait(false);
        }
    }

    private Func<Task>? NextOrClose(string key, Lane lane)
    {
        lock (gate)
        {
            if (lane.Waiting.TryDequeue(out var request)) return request;
            lanes.Remove(key);
            return null;
        }
    }

    private sealed class Lane
    {
        public Queue<Func<Task>> Waiting { get; } = new();

        public Task Runner { get; set; } = Task.CompletedTask;
    }
}
