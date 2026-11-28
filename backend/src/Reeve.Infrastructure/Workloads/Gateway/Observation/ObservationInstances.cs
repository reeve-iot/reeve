using StackExchange.Redis;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed class ObservationInstances(ObservationTransactions transactions)
{
    public Task<bool> RepairAsync(Guid instanceId, CancellationToken ct) =>
        transactions.RetryAsync(instanceId, "repair", async () =>
        {
            var snap = await transactions.ReadAsync(instanceId, ct).ConfigureAwait(false);
            if (!snap.Exists || snap.Get("s") is null) return (true, false);
            var stream = ObservationKeys.Stream(instanceId);
            var (streamLast, length) = await transactions.ReadStreamEndAsync(stream, ct).ConfigureAwait(false);
            if (StreamId.TryParse(snap.Get("lastId"), out var recorded) && recorded >= streamLast) return (true, true);

            var cur = ObservationKeys.Cur(instanceId);
            var tx = transactions.Guarded(snap, cur);
            tx.AddCondition(Condition.StreamLengthEqual(stream, length));
            _ = tx.HashSetAsync(cur, [new("lastId", streamLast.ToString()), ObservationTransactions.Rev()]);
            return (await transactions.CommitAsync(tx, ct).ConfigureAwait(false), true);
        }, ct);

    public Task ProbeWriteAsync(Guid instanceId, CancellationToken ct) =>
        transactions.Db.StringSetAsync(ObservationKeys.Probe(instanceId), 1, TimeSpan.FromMilliseconds(1000)).WaitAsync(ct);

    public Task RegisterAsync(Guid instanceId, CancellationToken ct) =>
        transactions.Db.SetAddAsync(ObservationKeys.Instances, instanceId.ToString("N")).WaitAsync(ct);

    public Task<long> CountAsync(CancellationToken ct) =>
        transactions.Db.SetLengthAsync(ObservationKeys.Instances).WaitAsync(ct);
}
