using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Alias("reeve.pool.InstanceHealthStatus")]
public enum InstanceHealthStatus
{
    Unknown,
    Healthy,
    Degraded,
    Unhealthy,
    Faulted,
    NotConfigured,
}

[GenerateSerializer, Immutable, Alias("reeve.pool.InstanceHealth")]
public sealed record InstanceHealth(
    [property: Id(0)] InstanceHealthStatus Status,
    [property: Id(1)] string? Message,
    [property: Id(2)] DateTimeOffset CheckedAtUtc);
