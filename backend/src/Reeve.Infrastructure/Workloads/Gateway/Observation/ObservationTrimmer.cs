using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed class ObservationTrimmer(ObservationTransactions transactions, ILogger logger)
{
    private const long TrimMarginBytes = 8 * 1024;
    private const int MaxTrimRounds = 64;
    private const int EstimatedRounds = 3;

    public async Task<long> TrimAsync(Guid instanceId, long shareBytes, CancellationToken ct)
    {
        var present = await transactions.Db.KeyExistsAsync([ObservationKeys.Stream(instanceId), ObservationKeys.Checkpoint(instanceId)])
            .WaitAsync(ct).ConfigureAwait(false);
        return present == 0 ? 0 : await TrimToShareAsync(instanceId, shareBytes, ct).ConfigureAwait(false);
    }

    public async Task<long> TrimToShareAsync(Guid instanceId, long share, CancellationToken ct)
    {
        var db = transactions.Db;
        var stream = ObservationKeys.Stream(instanceId);
        var ckpt = ObservationKeys.Checkpoint(instanceId);
        var trims = 0;
        for (var round = 0; ; round++)
        {
            var batch = db.CreateBatch();
            var lengthRead = batch.StreamLengthAsync(stream);
            var usageRead = batch.ExecuteAsync("MEMORY", "USAGE", stream, "SAMPLES", "0");
            var bytesRead = batch.HashGetAsync(ckpt, "bytes");
            batch.Execute();
            await Task.WhenAll(lengthRead, usageRead, bytesRead).WaitAsync(ct).ConfigureAwait(false);

            var length = lengthRead.Result;
            var used = ObservationValues.UsageOf(usageRead.Result);
            var checkpointBytes = ObservationValues.Num((string?)bytesRead.Result);
            var over = used + checkpointBytes > share;
            if (!over || (length == 0 && checkpointBytes == 0) || round == MaxTrimRounds)
            {
                if (over && round == MaxTrimRounds)
                    logger.LogWarning("Observation stream of {InstanceId} still holds {Bytes} bytes over its {Share}-byte share " +
                                      "after {Rounds} trim rounds.", instanceId, used + checkpointBytes - share, share, MaxTrimRounds);
                var measured = used + checkpointBytes;
                await db.StringSetAsync(ObservationKeys.Memory(instanceId), measured).WaitAsync(ct).ConfigureAwait(false);
                return measured;
            }

            if (checkpointBytes > share || length == 0)
            {
                await DropCheckpointAsync(ckpt, bytesRead.Result, ct).ConfigureAwait(false);
                continue;
            }

            var target = trims++ < EstimatedRounds
                ? Math.Min(length - 1, (long)Math.Floor((double)(share - checkpointBytes - TrimMarginBytes) * length / used))
                : length / 2;
            await db.StreamTrimAsync(stream, Math.Max(0, target), useApproximateMaxLength: false).WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task DropCheckpointAsync(RedisKey ckpt, RedisValue readBytes, CancellationToken ct)
    {
        var tx = transactions.Db.CreateTransaction();
        tx.AddCondition(Condition.HashEqual(ckpt, "bytes", readBytes));
        _ = tx.KeyDeleteAsync(ckpt);
        await transactions.CommitAsync(tx, ct).ConfigureAwait(false);
    }
}
