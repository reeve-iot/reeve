using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Application.Telemetry;
using Reeve.Cluster;
using Reeve.Cluster.Redis;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Cluster;

public sealed class WindowClaim(IRedisClaims claims, DomainMetrics metrics, ILogger<WindowClaim> logger)
{
    [SingleNodeState("Log de-duplication only, never consulted for a claim decision. Each replica reporting its own view of a Redis fault is the desired behaviour.")]
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);

    public async Task<bool> TryClaimAsync(string use, string key, TimeSpan window, string caller, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(use);
        if (string.IsNullOrEmpty(key) || window <= TimeSpan.Zero)
        {
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();

        ClaimResult result;
        try
        {
            result = await claims.ClaimAsync(use + ":" + key, window, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            metrics.RecordWindowClaimError(use);
            if (_warned.TryAdd(caller, 0))
            {
                logger.LogWarning(
                    "The {Use} claim for {Caller} could not be made ({FaultType}); admitting, so its window is not being enforced.",
                    use, caller, ex.GetType().Name);
            }

            return true;
        }

        _warned.TryRemove(caller, out _);
        return result switch
        {
            ClaimResult.Won => true,
            ClaimResult.Unknown => true,
            _ => false,
        };
    }
}
