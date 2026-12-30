using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed class AdapterSessionStates(Guid workloadInstanceId)
{
    private int dropNoted;

    public Guid WorkloadInstanceId { get; } = workloadInstanceId;

    internal bool SnapshotCame { get; private set; }

    internal IAdapterTelemetryIngestor? Receiver { get; private set; }

    internal void SnapshotGoesTo(IAdapterTelemetryIngestor? running)
    {
        if (SnapshotCame)
        {
            return;
        }

        SnapshotCame = true;
        Receiver = running;
    }

    internal bool NoteDrop() => Interlocked.Exchange(ref dropNoted, 1) == 0;
}
