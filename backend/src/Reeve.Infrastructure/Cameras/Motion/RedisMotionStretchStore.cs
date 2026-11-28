using Reeve.Contracts;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Cameras.Motion;

internal sealed class RedisMotionStretchStore(IConnectionMultiplexer redis) : IMotionStretchStore
{
    private const string QuietFrom = "quiet_from";
    private const string QuietUntil = "quiet_until";

    private IDatabase Database() => MotionRedis.Database(redis);

    public async Task<PtzQuietWindow?> GetPtzWindowAsync(Guid cameraId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fields = await Database()
            .HashGetAsync(MotionKeys.Ptz(cameraId), [QuietFrom, QuietUntil]).ConfigureAwait(false);
        return fields[0].HasValue && fields[1].HasValue && fields[0].TryParse(out long from) && fields[1].TryParse(out long until)
            ? new PtzQuietWindow(DateTimeOffset.FromUnixTimeMilliseconds(from), DateTimeOffset.FromUnixTimeMilliseconds(until))
            : null;
    }

    public async Task<MotionStretchRecord?> StartOrExtendAsync(
        Guid cameraId, MotionStretchRecord candidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (RedisKey)MotionKeys.Run(cameraId);
        var transaction = Database().CreateTransaction();
        var previous = transaction.StringSetAndGetAsync(key, candidate.Encode(), CameraMotionReporting.Hold, false, When.NotExists);
        _ = transaction.KeyExpireAsync(key, CameraMotionReporting.Hold);
        if (!await transaction.ExecuteAsync().ConfigureAwait(false))
        {
            throw new RedisException("The motion gate transaction was not executed.");
        }

        var value = await previous.ConfigureAwait(false);
        if (value.IsNull)
        {
            return null;
        }

        return MotionStretchRecord.TryDecode(value, out var running)
            ? running
            : new MotionStretchRecord(Guid.Empty, candidate.Onset, MotionStretchMode.Masked);
    }

    public async Task ExtendDueAsync(
        Guid cameraId, Guid stretchId, DateTimeOffset expectedEnd, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Database()
            .SortedSetAddAsync(
                MotionKeys.Due,
                MotionKeys.DueMember(cameraId, stretchId),
                MotionKeys.DueScore(expectedEnd),
                SortedSetWhen.Exists | SortedSetWhen.GreaterThan)
            .ConfigureAwait(false);
    }

    public async Task RecordPtzSignalAsync(
        Guid cameraId, DateTimeOffset signalAt, DateTimeOffset quietUntil, DateTimeOffset now, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (RedisKey)MotionKeys.Ptz(cameraId);
        var lifetime = quietUntil + CameraMotionReporting.Hold - now;
        if (lifetime < TimeSpan.FromMilliseconds(1))
        {
            lifetime = TimeSpan.FromMilliseconds(1);
        }

        var transaction = Database().CreateTransaction();
        _ = transaction.HashSetAsync(key, QuietFrom, signalAt.ToUnixTimeMilliseconds(), When.NotExists);
        _ = transaction.HashSetAsync(key, QuietUntil, quietUntil.ToUnixTimeMilliseconds());
        _ = transaction.KeyExpireAsync(key, lifetime, ExpireWhen.HasNoExpiry);
        _ = transaction.KeyExpireAsync(key, lifetime, ExpireWhen.GreaterThanCurrentExpiry);
        if (!await transaction.ExecuteAsync().ConfigureAwait(false))
        {
            throw new RedisException("The PTZ window transaction was not executed.");
        }
    }
}
