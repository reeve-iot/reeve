using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Reeve.Infrastructure.Plugins.Pools.External;

public sealed class PoolTokenUnreadableException(string poolId, Exception inner)
    : InvalidOperationException(
        $"The token of the pool '{poolId}' cannot be read with this installation's data protection keys, so its workload "
        + "cannot be given it. Rotate the pool's token in Extensions > Plugins > Pools.",
        inner)
{
    public string PoolId { get; } = poolId;
}

public sealed class PoolTokenProtector
{
    private const string Purpose = "Reeve.PluginPools.Token.v1";

    private readonly IDataProtector protector;

    public PoolTokenProtector(IDataProtectionProvider dataProtectionProvider)
    {
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        protector = dataProtectionProvider.CreateProtector(Purpose);
    }

    public string Protect(GeneratedPoolToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return protector.Protect(token.Raw);
    }

    public string Unprotect(string poolId, string protectedToken)
    {
        ArgumentNullException.ThrowIfNull(protectedToken);
        try
        {
            return protector.Unprotect(protectedToken);
        }
        catch (CryptographicException e)
        {
            throw new PoolTokenUnreadableException(poolId, e);
        }
    }
}
