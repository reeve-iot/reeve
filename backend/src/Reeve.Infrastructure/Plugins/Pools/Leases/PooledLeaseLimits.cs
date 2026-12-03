namespace Reeve.Infrastructure.Plugins.Pools.Leases;

internal static class PooledLeaseLimits
{
    public static readonly TimeSpan LossDeliveryDeadline = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan MinimumValidityAfterRenewal = TimeSpan.FromSeconds(10);
}
