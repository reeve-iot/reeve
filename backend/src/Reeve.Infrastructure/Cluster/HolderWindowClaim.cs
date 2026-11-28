using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Reeve.Application.Telemetry;
using Reeve.Workloads.Abstractions;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Cluster;

public sealed class HolderWindowClaim(Lazy<IConnectionMultiplexer> redis, DomainMetrics metrics, ILogger<HolderWindowClaim> logger)
{
    private readonly string _token = Guid.NewGuid().ToString("N");

    internal int MaxClaimAttempts { get; init; } = 4;

    internal Func<Task>? BeforeRenewal { get; init; }

    [SingleNodeState("Log de-duplication only, never consulted for a claim decision. Each replica reporting its own view of a Redis fault is the desired behaviour.")]
    private int _warned;

    public async Task<bool> TryClaimAsync(string use, string key, TimeSpan window, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(use);
        if (string.IsNullOrEmpty(key) || window <= TimeSpan.Zero)
        {
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var redisKey = KeyOf(use, key);
        bool admitted;
        try
        {
            admitted = await ClaimAsync(redis.Value.GetDatabase(), redisKey, window, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            metrics.RecordWindowClaimError(use);
            if (Interlocked.Exchange(ref _warned, 1) == 0)
            {
                logger.LogWarning(
                    "The {Use} holder claim could not be made ({FaultType}); admitting, so its window is not being enforced.",
                    use, ex.GetType().Name);
            }

            return true;
        }

        Interlocked.Exchange(ref _warned, 0);
        return admitted;
    }

    internal static RedisKey KeyOf(string use, string key) =>
        $"holder-claim:{use}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))}";

    private async Task<bool> ClaimAsync(IDatabase database, RedisKey redisKey, TimeSpan window, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxClaimAttempts; attempt++)
        {
            var holder = await database.StringSetAndGetAsync(redisKey, _token, window, keepTtl: false, When.NotExists, CommandFlags.None)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            if (holder.IsNull)
            {
                return true;
            }

            if (holder != _token)
            {
                return false;
            }

            if (BeforeRenewal is { } interleave)
            {
                await interleave().ConfigureAwait(false);
            }

            if (await database.StringSetAsync(redisKey, _token, window, ValueCondition.Equal(_token))
                    .WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        return true;
    }
}
