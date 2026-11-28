using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.Mutex;

public sealed class ClusterMutexProvider(
    IClusterSlots slots,
    IReplicaPhase phase,
    TimeProvider time,
    IOptions<ClusterOptions> cluster,
    IOptions<ClusterMutexOptions> options,
    ILogger<ClusterMutex> logger) : IClusterMutexProvider
{
    public async Task<IClusterMutex?> TryAcquireAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return (await AcquireAsync(key, Guid.NewGuid().ToString("N"), 1, cancellationToken).ConfigureAwait(false)).Mutex;
    }

    internal async Task<(IClusterMutex? Mutex, SlotAcquireResult Answer)> AcquireAsync(string key, string id, int limit, CancellationToken cancellationToken)
    {
        var settings = options.Value;

        var stop = new CancellationTokenSource();
        var phaseChange = phase.WaitForChangeAsync(ReplicaPhase.Serving, stop.Token);
        var granted = false;
        try
        {
            if (phaseChange.IsCompleted)
            {
                return (null, new SlotAcquireResult.NotServing());
            }

            var requested = time.GetTimestamp();
            var answer = await slots.AcquireAsync(key, id, limit, settings.TimeToLive, cancellationToken).ConfigureAwait(false);
            switch (answer)
            {
                case SlotAcquireResult.Acquired grant:
                    var mutex = new ClusterMutex(
                        slots, logger, time, key, id, grant.Token, requested,
                        settings.TimeToLive, settings.TimeToLive - cluster.Value.SafetyMargin, settings.RenewInterval, stop, phaseChange);
                    try
                    {
                        var started = mutex.Start();
                        granted = true;
                        return (started, answer);
                    }
                    catch
                    {
                        await ReleaseGrantedAsync(key, id, grant.Token).ConfigureAwait(false);
                        throw;
                    }

                case SlotAcquireResult.Unknown:
                    await ReleaseUnknownAsync(key, id).ConfigureAwait(false);
                    return (null, answer);
                default:
                    return (null, answer);
            }
        }
        finally
        {
            if (!granted)
            {
                await stop.CancelAsync().ConfigureAwait(false);
                stop.Dispose();
            }
        }
    }

    private async Task ReleaseGrantedAsync(string key, string id, Guid token)
    {
        try
        {
            await slots.ReleaseAsync(key, id, token, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Mutex {Key} could not start and its release failed; the key stays taken until the slot's time to live.", key);
        }
    }

    private async Task ReleaseUnknownAsync(string key, string id)
    {
        try
        {
            await slots.ReleaseAsync(key, id, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "The grant of mutex {Key} was not known and its release failed; the key stays taken until the slot's time to live.", key);
        }
    }
}
