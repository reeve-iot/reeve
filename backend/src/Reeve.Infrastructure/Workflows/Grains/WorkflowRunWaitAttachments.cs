using Reeve.Infrastructure.Workflows.Waking;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunWaitAttachments(Guid executionId, WorkflowRunWaitSources sources, Action<MachineRunDelivery> deliver)
{
    private readonly Lock gate = new();
    private readonly HashSet<string> attached = new(StringComparer.Ordinal);
    private MachineRunRow? latest;
    private long sequence;

    public void Read(MachineRunRow? row)
    {
        Held? over = null;
        lock (gate)
        {
            latest = row;
            if (attached.Count > 0 && !IsParkedAt(sequence))
            {
                over = Take();
            }
        }

        Detach(over);
    }

    public async Task CommittedAsync(MachineRunTarget target, MachineRunCommitResult result)
    {
        switch (result)
        {
            case MachineRunCommitResult.Committed committed:
                await MovedAsync(target, committed.Row).ConfigureAwait(false);
                break;
            case MachineRunCommitResult.PlaceTaken taken:
                Read(taken.Current);
                break;
            case MachineRunCommitResult.Conflict conflict:
                Read(conflict.Current);
                break;
            case MachineRunCommitResult.Missing:
                Read(null);
                break;
            default:
                throw new InvalidOperationException($"The store answered a commit the wait does not know: {result.GetType().Name}.");
        }
    }

    public void Delivered(string key, long waitSequence)
    {
        if (!sources.Owns(key))
        {
            return;
        }

        lock (gate)
        {
            if (IsParkedAt(waitSequence))
            {
                sequence = waitSequence;
                attached.Add(key);
                return;
            }

            if (latest is { } row && waitSequence > row.WaitSequence)
            {
                return;
            }

            if (sequence == waitSequence)
            {
                attached.Remove(key);
            }
        }

        sources.Detach(executionId, key, waitSequence);
    }

    private async Task MovedAsync(MachineRunTarget target, MachineRunRow row)
    {
        Held? over = null;
        var parking = new List<(IWorkflowRunWaitSource Source, IReadOnlyList<string> Keys)>();
        lock (gate)
        {
            latest = row;
            if (target is not MachineRunTarget.Parked parked)
            {
                over = Take();
            }
            else
            {
                var claims = sources.All
                    .Select(source => (Source: source, Keys: source.Claim(parked.Keys)))
                    .Where(claim => claim.Keys.Count > 0)
                    .ToList();
                var known = sequence == row.WaitSequence && claims.All(claim => claim.Keys.All(attached.Contains));
                if (sequence != row.WaitSequence)
                {
                    over = Take();
                }

                if (!known)
                {
                    sequence = row.WaitSequence;
                    attached.UnionWith(claims.SelectMany(claim => claim.Keys));
                    parking = claims;
                }
            }
        }

        Detach(over);

        foreach (var (source, keys) in parking)
        {
            if (await source.AttachAsync(executionId, keys, row.WaitSequence, row.OwnerUserId).ConfigureAwait(false) is { } delivery)
            {
                deliver(delivery);
            }
        }
    }

    private bool IsParkedAt(long waitSequence) =>
        latest is { State: MachineRunState.Parked } parked && parked.WaitSequence == waitSequence;

    private Held Take()
    {
        var held = new Held([.. attached], sequence);
        attached.Clear();
        return held;
    }

    private void Detach(Held? over)
    {
        if (over is not { } wait)
        {
            return;
        }

        foreach (var key in wait.Keys)
        {
            sources.Detach(executionId, key, wait.Sequence);
        }
    }

    private readonly record struct Held(string[] Keys, long Sequence);
}
