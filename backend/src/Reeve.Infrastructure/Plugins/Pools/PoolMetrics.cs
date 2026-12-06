using System.Diagnostics.Metrics;

namespace Reeve.Infrastructure.Plugins.Pools;

public static class PoolMeters
{
    public const string MeterName = "Reeve.Infrastructure.Plugins";
}

internal sealed class PoolMetrics : IDisposable
{
    private readonly Meter meter;
    private readonly Counter<long> restarts;

    internal PoolMetrics()
    {
        meter = new Meter(PoolMeters.MeterName, null, null, this);
        restarts = meter.CreateCounter<long>("reeve_pool_restarts_total");
    }

    internal void Restarted(string poolId) =>
        restarts.Add(1, new KeyValuePair<string, object?>("pool_id", poolId));

    public void Dispose() => meter.Dispose();
}
