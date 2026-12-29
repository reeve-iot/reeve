using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Workflows.Waking;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunDeviceWait(Guid executionId, DevicePropertyWaits waits, Action<MachineRunDelivery> deliver)
{
    private readonly Lock gate = new();
    private MachineRunRow? latest;
    private Attachment? attached;

    public void Read(MachineRunRow? row)
    {
        Attachment? over = null;
        lock (gate)
        {
            latest = row;
            if (attached is { } wait && !IsParkedAt(wait.Sequence))
            {
                over = wait;
                attached = null;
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
        if (!PropertyWaitKey.TryParse(key, out _, out _))
        {
            return;
        }

        var delivered = new Attachment(key, waitSequence);
        lock (gate)
        {
            if (IsParkedAt(waitSequence))
            {
                attached = delivered;
                return;
            }

            if (latest is { } row && waitSequence > row.WaitSequence)
            {
                return;
            }

            if (attached == delivered)
            {
                attached = null;
            }
        }

        waits.Detach(executionId, key, waitSequence);
    }

    private async Task MovedAsync(MachineRunTarget target, MachineRunRow row)
    {
        Attachment? over = null;
        WaitingRun? parking = null;
        var deviceId = Guid.Empty;
        lock (gate)
        {
            latest = row;
            if (target is not MachineRunTarget.Parked parked)
            {
                over = attached;
                attached = null;
            }
            else
            {
                foreach (var key in parked.Keys)
                {
                    if (PropertyWaitKey.TryParse(key, out deviceId, out var property))
                    {
                        attached = new Attachment(key, row.WaitSequence);
                        parking = new WaitingRun(executionId, property, row.WaitSequence, row.OwnerUserId);
                        break;
                    }
                }
            }
        }

        Detach(over);

        if (parking is not null && await waits.AttachAsync(deviceId, parking).ConfigureAwait(false) is { } delivery)
        {
            deliver(delivery);
        }
    }

    private bool IsParkedAt(long waitSequence) =>
        latest is { State: MachineRunState.Parked } parked && parked.WaitSequence == waitSequence;

    private void Detach(Attachment? over)
    {
        if (over is { } wait)
        {
            waits.Detach(executionId, wait.Key, wait.Sequence);
        }
    }

    private readonly record struct Attachment(string Key, long Sequence);
}
