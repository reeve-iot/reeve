using StackExchange.Redis;

namespace Reeve.Infrastructure.Cameras.Motion;

internal sealed class RedisMotionStretchLedger(IConnectionMultiplexer redis) : IMotionStretchLedger
{
    private const string CameraField = "camera";
    private const string OnsetField = "onset";
    private const string AnnouncedField = "announced";

    private IDatabase Database() => MotionRedis.Database(redis);

    public async Task<Guid?> GetOpenStretchAsync(Guid cameraId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var value = await Database().StringGetAsync(MotionKeys.Open(cameraId)).ConfigureAwait(false);
        return value.HasValue && Guid.TryParseExact(value.ToString(), "N", out var stretchId) ? stretchId : null;
    }

    public async Task WriteOpeningAsync(
        Guid cameraId, Guid stretchId, DateTimeOffset onset, DateTimeOffset expectedEnd, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var transaction = Database().CreateTransaction();
        _ = transaction.HashSetAsync(
            MotionKeys.Stretch(stretchId),
            [
                new HashEntry(CameraField, cameraId.ToString("N")),
                new HashEntry(OnsetField, onset.ToUnixTimeMilliseconds()),
                new HashEntry(AnnouncedField, 0),
            ]);
        _ = transaction.StringSetAsync(MotionKeys.Open(cameraId), stretchId.ToString("N"));
        _ = transaction.SortedSetAddAsync(
            MotionKeys.Due, MotionKeys.DueMember(cameraId, stretchId), MotionKeys.DueScore(expectedEnd), SortedSetWhen.GreaterThan);
        if (!await transaction.ExecuteAsync().ConfigureAwait(false))
        {
            throw new RedisException("The stretch opening transaction was not executed.");
        }
    }

    public async Task ExtendExpectedEndAsync(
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

    public async Task MarkAnnouncedAsync(Guid stretchId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (RedisKey)MotionKeys.Stretch(stretchId);
        var transaction = Database().CreateTransaction();
        transaction.AddCondition(Condition.KeyExists(key));
        _ = transaction.HashSetAsync(key, AnnouncedField, 1);
        await transaction.ExecuteAsync().ConfigureAwait(false);
    }

    public async Task<DateTimeOffset?> GetExpectedEndAsync(Guid cameraId, Guid stretchId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var score = await Database().SortedSetScoreAsync(MotionKeys.Due, MotionKeys.DueMember(cameraId, stretchId)).ConfigureAwait(false);
        return score is { } milliseconds ? DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds) : null;
    }

    public async Task<MotionStretchEntry?> GetEntryAsync(Guid stretchId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fields = await Database().HashGetAsync(MotionKeys.Stretch(stretchId), [OnsetField, AnnouncedField]).ConfigureAwait(false);
        return fields[0].HasValue && fields[0].TryParse(out long onsetMs)
            ? new MotionStretchEntry(
                DateTimeOffset.FromUnixTimeMilliseconds(onsetMs),
                fields[1].HasValue && string.Equals(fields[1], "1", StringComparison.Ordinal))
            : null;
    }

    public async Task<MotionRunState> GetRunStateAsync(Guid cameraId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (RedisKey)MotionKeys.Run(cameraId);
        var batch = Database().CreateBatch();
        var value = batch.StringGetAsync(key);
        var lifetime = batch.KeyTimeToLiveAsync(key);
        batch.Execute();
        var held = await value.ConfigureAwait(false);
        var left = await lifetime.ConfigureAwait(false);

        Guid? stretchId = held.HasValue && MotionStretchRecord.TryDecode(held.ToString(), out var record) ? record.StretchId : null;
        return new MotionRunState(stretchId, left ?? TimeSpan.Zero);
    }

    public async Task<bool> TryClaimAsync(Guid stretchId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await Database()
            .StringSetAsync(MotionKeys.Closing(stretchId), "1", MotionStretchTiming.ClaimLifetime, When.NotExists)
            .ConfigureAwait(false);
    }

    public async Task CompleteAsync(Guid cameraId, Guid stretchId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var transaction = Database().CreateTransaction();
        _ = transaction.SortedSetRemoveAsync(MotionKeys.Due, MotionKeys.DueMember(cameraId, stretchId));
        _ = transaction.KeyDeleteAsync(MotionKeys.Stretch(stretchId));
        if (!await transaction.ExecuteAsync().ConfigureAwait(false))
        {
            throw new RedisException("The stretch close transaction was not executed.");
        }

        var pointer = (RedisKey)MotionKeys.Open(cameraId);
        var clear = Database().CreateTransaction();
        clear.AddCondition(Condition.StringEqual(pointer, stretchId.ToString("N")));
        _ = clear.KeyDeleteAsync(pointer);
        await clear.ExecuteAsync().ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> GetOverdueAsync(DateTimeOffset cutoff, int limit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var members = await Database()
            .SortedSetRangeByScoreAsync(MotionKeys.Due, double.NegativeInfinity, MotionKeys.DueScore(cutoff), Exclude.None, Order.Ascending, 0, limit)
            .ConfigureAwait(false);
        return members.Select(member => member.ToString()).ToArray();
    }
}
