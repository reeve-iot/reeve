using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Tests.Types;

internal sealed class TriggerFireAnswers
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly object gate = new();
    private readonly List<TriggerFireRequest> requests = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];

    public PoolCallException? Fault { get; set; }

    public IReadOnlyList<TriggerFireRequest> Requests
    {
        get
        {
            lock (gate)
            {
                return [.. requests];
            }
        }
    }

    public Task<PoolEmpty> AnswerAsync(TriggerFireRequest request)
    {
        lock (gate)
        {
            requests.Add(request);
            foreach (var entry in waiting.Where(entry => requests.Count >= entry.Count).ToList())
            {
                waiting.Remove(entry);
                entry.Signal.TrySetResult();
            }
        }

        return Fault is { } fault ? Task.FromException<PoolEmpty>(fault) : Task.FromResult(new PoolEmpty());
    }

    public async Task WaitForAsync(int count)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (requests.Count >= count)
            {
                return;
            }

            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((count, signal));
        }

        try
        {
            await signal.Task.WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Gave up after {HangGuard.TotalSeconds:0} seconds waiting for {count} trigger fires to reach the backend; {Requests.Count} did.");
        }
    }
}
