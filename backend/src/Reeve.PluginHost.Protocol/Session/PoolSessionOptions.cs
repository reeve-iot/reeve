namespace Reeve.PluginHost.Protocol.Session;

public sealed record PoolSessionOptions
{
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(PoolLiveness.DefaultHeartbeatSeconds);
    public TimeSpan LivenessTimeout { get; init; } = TimeSpan.FromSeconds(PoolLiveness.DefaultHeartbeatSeconds * PoolLiveness.Multiple);
    public int MaxConcurrentInbound { get; init; } = 64;
    public TimeSpan DisposeDrainTimeout { get; init; } = TimeSpan.FromSeconds(5);
}
