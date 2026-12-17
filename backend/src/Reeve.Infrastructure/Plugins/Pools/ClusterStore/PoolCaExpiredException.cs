namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public sealed class PoolCaExpiredException(DateTimeOffset expiredAt)
    : InvalidOperationException(
        $"The pool certificate authority expired at {expiredAt:u}, so no pool certificate can be issued. Delete the row of "
        + "integration.integration_settings whose integration_key is 'poolCluster' and whose setting_key is 'ca', then restart "
        + "every backend replica: Reeve creates a new authority, and every pool fetches a new certificate when it next starts.");
