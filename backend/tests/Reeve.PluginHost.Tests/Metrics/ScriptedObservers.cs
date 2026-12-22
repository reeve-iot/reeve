using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Tests.Metrics;

internal sealed class ScriptedObservers : IHostObservers
{
    private readonly object gate = new();
    private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];
    private volatile IReadOnlyDictionary<string, string> live;
    private int reads;

    public ScriptedObservers(params (string ReplicaId, string Incarnation)[] registrations) =>
        live = registrations.ToDictionary(pair => pair.ReplicaId, pair => pair.Incarnation, StringComparer.Ordinal);

    public bool Unreadable { get; set; }

    public void Register(params (string ReplicaId, string Incarnation)[] registrations) =>
        live = registrations.ToDictionary(pair => pair.ReplicaId, pair => pair.Incarnation, StringComparer.Ordinal);

    public Task ReadAsync(int count)
    {
        lock (gate)
        {
            if (reads >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((count, signal));
            return signal.Task;
        }
    }

    public Task<IPoolHostObserver?> FindAsync(string? home, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<LiveReplicas> LiveAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyDictionary<string, string>?> IncarnationsAsync(CancellationToken cancellationToken)
    {
        var unreadable = Unreadable;
        var snapshot = live;
        lock (gate)
        {
            reads++;
            foreach (var entry in waiting.Where(entry => reads >= entry.Count).ToList())
            {
                waiting.Remove(entry);
                entry.Signal.TrySetResult();
            }
        }

        return unreadable
            ? throw new InvalidOperationException("The registry cannot be read.")
            : Task.FromResult<IReadOnlyDictionary<string, string>?>(snapshot);
    }
}
