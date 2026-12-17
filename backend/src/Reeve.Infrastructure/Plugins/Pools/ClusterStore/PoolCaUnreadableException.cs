using System.Security.Cryptography;

namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public sealed class PoolCaUnreadableException(Exception inner)
    : InvalidOperationException(
        "The pool certificate authority cannot be read with this installation's data protection keys. Restore the keys, "
        + "or delete the row of integration.integration_settings whose integration_key is 'poolCluster' and whose "
        + "setting_key is 'ca': Reeve then creates a new authority, and every pool fetches a new certificate when it next starts.",
        inner)
{
    public static PoolCaUnreadableException From(CryptographicException exception) => new(exception);
}
