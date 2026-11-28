namespace Reeve.PluginAbstractions;

/// <summary>OPTIONAL: publishes and restores plugin state for an instance. Without it, a gap stays open
/// until the plugin's own recovery reports completeness.</summary>
public interface IAdapterObservationCheckpointSource
{
    /// <summary>Called on the owner. Complete means the plugin vouches the state is whole; null when there
    /// is nothing to publish. A checkpoint MUST NOT contain secrets.</summary>
    ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct);

    /// <summary>Replaces this replica's state for the instance. Never called while this process holds a live
    /// session for it, nor concurrently with that instance's ingestor or observer.</summary>
    ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct);
}

/// <summary>A plugin-serialised state snapshot and whether the plugin vouches it is complete.</summary>
public sealed record AdapterObservationCheckpoint(string Json, bool Complete);
