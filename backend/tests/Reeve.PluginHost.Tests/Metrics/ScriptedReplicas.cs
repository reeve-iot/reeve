using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Tests.Metrics;

internal sealed class ScriptedReplicas : IHostReplicas
{
    private readonly object gate = new();
    private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];
    private volatile IReadOnlyList<LiveReplica> live;
    private volatile bool complete = true;
    private int looks;

    public ScriptedReplicas(params (string ReplicaId, string Incarnation)[] registrations) => live = Of(registrations);

    public bool Complete
    {
        get
        {
            var answer = complete;
            lock (gate)
            {
                looks++;
                foreach (var entry in waiting.Where(entry => looks >= entry.Count).ToList())
                {
                    waiting.Remove(entry);
                    entry.Signal.TrySetResult();
                }
            }

            return answer;
        }
        set => complete = value;
    }

    public IReadOnlyList<LiveReplica> Live => live;

    public void Register(params (string ReplicaId, string Incarnation)[] registrations) => live = Of(registrations);

    public Task LookedAtAsync(int count)
    {
        lock (gate)
        {
            if (looks >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((count, signal));
            return signal.Task;
        }
    }

    public LiveReplica? For(Guid instanceId, LiveReplica? except = null) => throw new NotSupportedException();

    public LiveReplica? Find(string replicaId) => throw new NotSupportedException();

    public void Unreachable(LiveReplica replica) => throw new NotSupportedException();

    public Task ReadAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    private static IReadOnlyList<LiveReplica> Of((string ReplicaId, string Incarnation)[] registrations) =>
        [.. registrations.Select(registration => new LiveReplica(registration.ReplicaId, registration.Incarnation, null, null!))];
}
