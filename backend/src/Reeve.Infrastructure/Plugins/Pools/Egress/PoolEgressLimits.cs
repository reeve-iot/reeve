namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal static class PoolEgressLimits
{
    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    public const int MaxConnectionsPerInstance = 256;

    public const int MaxPendingHandshakes = 128;

    public const int PendingPerSource = 64;

    public const int MaxDialsPerInstance = 32;
}
