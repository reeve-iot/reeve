using Orleans;
using Reeve.Application.Bootstrap;
using Reeve.Application.Workflows;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed class BackendClusterGate : IBackendCluster
{
    private volatile Snapshot current;

    public BackendClusterGate(ISafeModeState safeMode)
    {
        current = safeMode.IsActive
            ? new Snapshot(new BackendSiloStatus(BackendSiloState.SafeMode, safeMode.Reason), null)
            : new Snapshot(new BackendSiloStatus(BackendSiloState.Starting, null), null);
    }

    public BackendSiloStatus Status => current.Status;

    public IGrainFactory Grains
    {
        get
        {
            var snapshot = current;
            return snapshot.Grains ?? throw new WorkflowHostStartingException(Describe(snapshot.Status));
        }
    }

    public void Up(IGrainFactory grains) =>
        current = new Snapshot(new BackendSiloStatus(BackendSiloState.Up, null), grains);

    public void Restarting(string reason) =>
        current = new Snapshot(new BackendSiloStatus(BackendSiloState.Restarting, reason), null);

    private static string Describe(BackendSiloStatus status) => status.State switch
    {
        BackendSiloState.SafeMode =>
            "This replica runs in safe mode and has no silo in the backend cluster, so it cannot run workflows.",
        BackendSiloState.Restarting =>
            $"The silo of this replica in the backend cluster is restarting ({status.Detail}). Try again shortly.",
        _ => "The silo of this replica in the backend cluster is starting. Try again shortly.",
    };

    private sealed record Snapshot(BackendSiloStatus Status, IGrainFactory? Grains);
}
