using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Reeve.Application.Authentication;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Authentication;

public sealed class ClusterOidcRefreshLease(IClusterSlots slots, ILogger<ClusterOidcRefreshLease> logger) : IOidcRefreshLease
{
    internal static string KeyOf(string sessionId) =>
        "oidc-refresh:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)));

    public async Task<OidcRefreshLeaseOutcome> TryTakeAsync(
        string sessionId, string holder, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        var key = KeyOf(sessionId);
        var answer = await slots.AcquireAsync(key, holder, 1, ttl, cancellationToken).ConfigureAwait(false);
        var retried = answer is SlotAcquireResult.Unknown;
        if (retried)
        {
            answer = await slots.AcquireAsync(key, holder, 1, ttl, cancellationToken).ConfigureAwait(false);
        }

        switch (answer)
        {
            case SlotAcquireResult.Acquired:
                return OidcRefreshLeaseOutcome.Taken;
            case SlotAcquireResult.Full:
                return OidcRefreshLeaseOutcome.Held;
            default:
                if (retried && answer is not SlotAcquireResult.Full)
                {
                    await ReleaseUnknownAsync(sessionId, holder).ConfigureAwait(false);
                }

                return OidcRefreshLeaseOutcome.Refused;
        }
    }

    public Task ReleaseAsync(string sessionId, string holder, CancellationToken cancellationToken = default) =>
        slots.ReleaseAsync(KeyOf(sessionId), holder, null, cancellationToken);

    private async Task ReleaseUnknownAsync(string sessionId, string holder)
    {
        try
        {
            await ReleaseAsync(sessionId, holder, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "An OIDC refresh lease whose grant was not known could not be released; it ends at its time to live.");
        }
    }
}
