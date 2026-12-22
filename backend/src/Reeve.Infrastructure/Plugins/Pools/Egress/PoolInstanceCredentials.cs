using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed class PoolInstanceCredentials(IDataProtectionProvider dataProtection, Func<IPooledInstanceHosts> hosts, PoolEgressGrants grants)
{
    private const string Purpose = "Reeve.Plugins.PoolEgress";

    public PoolEgressCredentials Issue(Guid instanceId, string poolId) =>
        new(instanceId.ToString("N"), Base64Url.EncodeToString(ProtectorOf(instanceId).Protect(Encoding.UTF8.GetBytes(poolId))));

    public async Task<PoolEgressGrant?> AuthenticateAsync(byte[] username, byte[] password, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(Encoding.UTF8.GetString(username), "N", out var instanceId)
            || PoolOf(instanceId, password) is not { } poolId)
        {
            return null;
        }

        try
        {
            var host = await hosts().GetAsync(instanceId, poolId, cancellationToken).ConfigureAwait(false);
            return grants.OfInstance(host.Binding);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private string? PoolOf(Guid instanceId, byte[] password)
    {
        try
        {
            return Encoding.UTF8.GetString(ProtectorOf(instanceId).Unprotect(Base64Url.DecodeFromUtf8(password)));
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private IDataProtector ProtectorOf(Guid instanceId) => dataProtection.CreateProtector(Purpose, instanceId.ToString("N"));
}
