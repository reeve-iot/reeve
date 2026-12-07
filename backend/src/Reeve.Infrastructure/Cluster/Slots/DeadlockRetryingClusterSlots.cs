using Microsoft.Extensions.Logging;
using Npgsql;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Slots;

public sealed partial class DeadlockRetryingClusterSlots(IClusterSlots inner, ILogger<DeadlockRetryingClusterSlots> logger) : IClusterSlots
{
    public async Task<SlotAcquireResult> AcquireAsync(string key, string id, int limit, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        try
        {
            return await inner.AcquireAsync(key, id, limit, ttl, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.DeadlockDetected)
        {
            LogSlotAcquireDeadlockRetry(logger, key);
        }

        return await inner.AcquireAsync(key, id, limit, ttl, cancellationToken).ConfigureAwait(false);
    }

    public Task<SlotRenewResult> RenewAsync(string key, string id, Guid token, TimeSpan ttl, CancellationToken cancellationToken = default)
        => inner.RenewAsync(key, id, token, ttl, cancellationToken);

    public Task<bool> ReleaseAsync(string key, string id, Guid? token, CancellationToken cancellationToken = default)
        => inner.ReleaseAsync(key, id, token, cancellationToken);

    public Task<IReadOnlyList<SlotHolder>> ReadHoldersAsync(string key, CancellationToken cancellationToken = default)
        => inner.ReadHoldersAsync(key, cancellationToken);

    [LoggerMessage(Level = LogLevel.Information, Message = "Slot acquire of {Key} lost a deadlock; retrying once.")]
    private static partial void LogSlotAcquireDeadlockRetry(ILogger logger, string key);
}
