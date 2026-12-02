namespace Reeve.PluginHost.Protocol.Session;

public sealed record PoolSessionOptions
{
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan LivenessTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public int MaxConcurrentInbound { get; init; } = 64;
    public TimeSpan DisposeDrainTimeout { get; init; } = TimeSpan.FromSeconds(5);
}
