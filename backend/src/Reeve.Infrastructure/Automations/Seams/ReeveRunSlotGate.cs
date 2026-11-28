using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Workloads.Abstractions;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Automations.Seams;

public sealed class ReeveRunSlotGate(ClusterMutexProvider mutexes, IReplicaPhase phase, ILogger<ReeveRunSlotGate> logger) : IWorkflowRunSlotGate, IAsyncDisposable
{
    [SingleNodeState("The slots this process holds and renews. A restarted process forgets them, and they end at their time to live.")]
    private readonly ConcurrentDictionary<string, IClusterMutex> held = new();

    [SingleNodeState("Releases this process has started and not finished; an acquire waits for them, and a peer's acquire cannot.")]
    private readonly ConcurrentDictionary<Task, byte> releasing = new();

    public static string KeyOf(Guid workflowId) => $"workflow-run-slot:{workflowId:N}";

    public async Task<bool> TryAcquireAsync(Guid workflowId, string slotToken, int maxConcurrent, CancellationToken ct)
    {
        try
        {
            await WaitForReleasesAsync(ct).ConfigureAwait(false);
            if (held.TryGetValue(slotToken, out var previous))
            {
                if (phase.Current != ReplicaPhase.Serving)
                {
                    return false;
                }

                if (await previous.IsValidAsync(ct).ConfigureAwait(false))
                {
                    return true;
                }

                held.TryRemove(new KeyValuePair<string, IClusterMutex>(slotToken, previous));
                await DisposeAsync(previous).ConfigureAwait(false);
            }

            for (var attempt = 0; ; attempt++)
            {
                var (mutex, answer) = await mutexes.AcquireAsync(KeyOf(workflowId), slotToken, maxConcurrent, ct).ConfigureAwait(false);
                switch (answer)
                {
                    case SlotAcquireResult.Acquired when mutex is not null:
                        held[slotToken] = mutex;
                        return true;
                    case SlotAcquireResult.Unknown when attempt == 0:
                        continue;
                    case SlotAcquireResult.Unknown:
                        logger.LogWarning("The run slot of workflow {WorkflowId} was not answered twice; the run is admitted on its in-process permit.", workflowId);
                        return true;
                    default:
                        return false;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "The run slot of workflow {WorkflowId} could not be asked for; the run is admitted on its in-process permit.", workflowId);
            return true;
        }
    }

    public Task<bool> RenewAsync(Guid workflowId, string slotToken, CancellationToken ct) =>
        phase.Current == ReplicaPhase.Serving && held.TryGetValue(slotToken, out var mutex) ? mutex.IsValidAsync(ct) : Task.FromResult(false);

    public Task ReleaseAsync(Guid workflowId, string slotToken)
    {
        if (!held.TryRemove(slotToken, out var mutex))
        {
            return Task.CompletedTask;
        }

        var release = DisposeAsync(mutex);
        releasing[release] = 0;
        _ = release.ContinueWith(static (done, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(done, out _), releasing, TaskScheduler.Default);
        return release;
    }

    private async Task WaitForReleasesAsync(CancellationToken ct)
    {
        if (!releasing.IsEmpty)
        {
            await Task.WhenAll(releasing.Keys).WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var slotToken in held.Keys)
        {
            if (held.TryRemove(slotToken, out var mutex))
            {
                await DisposeAsync(mutex).ConfigureAwait(false);
            }
        }

        await Task.WhenAll(releasing.Keys).ConfigureAwait(false);
    }

    private async Task DisposeAsync(IClusterMutex mutex)
    {
        try
        {
            await mutex.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Ending the run slot {Key} failed; it ends at its time to live.", mutex.Key);
        }
    }
}
