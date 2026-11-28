namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

public sealed class ObservationStoreContentionException(Guid instanceId, string operation, int attempts)
    : Exception($"Observation {operation} for instance {instanceId} lost {attempts} optimistic attempts in a row.")
{
    public Guid InstanceId { get; } = instanceId;
    public string Operation { get; } = operation;
    public int Attempts { get; } = attempts;
}

public sealed class ObservationStoreCorruptionException : Exception
{
    public ObservationStoreCorruptionException(Guid instanceId, string operation, string detail, bool committed, Exception? inner)
        : base($"Observation {operation} for instance {instanceId} found its keys inconsistent: {detail}", inner)
    {
        InstanceId = instanceId;
        Operation = operation;
        Committed = committed;
    }

    public Guid InstanceId { get; }
    public string Operation { get; }

    public bool Committed { get; }
}
