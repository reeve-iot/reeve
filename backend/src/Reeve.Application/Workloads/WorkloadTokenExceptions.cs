namespace Reeve.Application.Workloads;

public sealed class WorkloadSeedTokenRetiredException(Guid instanceId, string prefix)
    : Exception($"The provisioned workload token {prefix}… for instance {instanceId} was revoked, has expired or belongs to another instance; it stays retired. Provision a new token and restart the backend.")
{
    public Guid InstanceId { get; } = instanceId;

    public string Prefix { get; } = prefix;
}
