using StackExchange.Redis;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed class ObservationSweepStore(ObservationRedisConnection connection, ObservationTransactions transactions)
{
    public const int BatchSize = 128;

    public const int ScanCount = 1000;

    private static readonly RedisValue[] ScanFields = ["s", "opt", "closed", "closedAt", "nextGen"];
    private static readonly RedisValue Alive = "1";

    public async Task<ObservationCursorScan> ScanCursorsAsync(CancellationToken ct)
    {
        var multiplexer = connection.Multiplexer;
        var failures = 0;
        void OnFailed(object? sender, ConnectionFailedEventArgs e) => Interlocked.Increment(ref failures);
        multiplexer.ConnectionFailed += OnFailed;
        try
        {
            var scanned = new List<ObservationInstanceScan>();
            var page = new List<Guid>(BatchSize);
            var cursors = new HashSet<Guid>();
            var holders = new HashSet<Guid>();
            var complete = true;
            var primaries = 0;
            foreach (var endpoint in multiplexer.GetEndPoints())
            {
                var server = multiplexer.GetServer(endpoint);
                if (!server.IsConnected)
                {
                    complete = false;
                    continue;
                }

                if (server.IsReplica) continue;
                primaries++;
                await ScanKeysAsync(server, scanned, page, cursors, holders, ct).ConfigureAwait(false);

                await ReadPageAsync(page, scanned, ct).ConfigureAwait(false);
                if (!server.IsConnected || server.IsReplica) complete = false;
            }

            holders.ExceptWith(cursors);
            return new ObservationCursorScan(scanned, complete && primaries > 0 && Volatile.Read(ref failures) == 0,
                [.. holders]);
        }
        finally
        {
            multiplexer.ConnectionFailed -= OnFailed;
        }
    }

    private async Task ScanKeysAsync(
        IServer server,
        List<ObservationInstanceScan> scanned,
        List<Guid> page,
        HashSet<Guid> cursors,
        HashSet<Guid> holders,
        CancellationToken ct)
    {
        await foreach (var key in server.KeysAsync(transactions.Db.Database, ObservationKeys.ScanPattern, ScanCount)
                           .WithCancellation(ct).ConfigureAwait(false))
        {
            if (ObservationKeys.Parse(key) is not { } parsed) continue;
            var (instanceId, kind) = parsed;
            if (kind != ObservationKeyKind.Cursor)
            {
                if (kind != ObservationKeyKind.Probe) holders.Add(instanceId);
                continue;
            }

            if (!cursors.Add(instanceId)) continue;
            page.Add(instanceId);
            if (page.Count >= BatchSize) await ReadPageAsync(page, scanned, ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlySet<Guid>> WithoutCursorAsync(IReadOnlyList<Guid> instanceIds, CancellationToken ct)
    {
        var gone = new HashSet<Guid>();
        foreach (var chunk in instanceIds.Chunk(BatchSize))
        {
            var batch = transactions.Db.CreateBatch();
            var reads = chunk.Select(id => batch.KeyExistsAsync(ObservationKeys.Cur(id))).ToList();
            batch.Execute();
            await Task.WhenAll(reads).WaitAsync(ct).ConfigureAwait(false);
            for (var i = 0; i < chunk.Length; i++)
                if (!reads[i].Result) gone.Add(chunk[i]);
        }

        return gone;
    }

    public async Task<IReadOnlyDictionary<Guid, long?>> ReadMeasuredAsync(IReadOnlyList<Guid> instanceIds, CancellationToken ct)
    {
        var measured = new Dictionary<Guid, long?>(instanceIds.Count);
        foreach (var chunk in instanceIds.Chunk(BatchSize))
        {
            var batch = transactions.Db.CreateBatch();
            var reads = chunk.Select(id => batch.StringGetAsync(ObservationKeys.Memory(id))).ToList();
            batch.Execute();
            await Task.WhenAll(reads).WaitAsync(ct).ConfigureAwait(false);
            for (var i = 0; i < chunk.Length; i++)
                measured[chunk[i]] = ObservationValues.TryLong((string?)reads[i].Result, out var bytes) ? bytes : null;
        }

        return measured;
    }

    public Task<bool> ExtendAliveAsync(TimeSpan ttl, CancellationToken ct) =>
        transactions.Db.StringSetAsync(ObservationKeys.Alive, Alive, ttl, When.Exists).WaitAsync(ct);

    public Task<bool> CreateAliveAsync(TimeSpan ttl, CancellationToken ct) =>
        transactions.Db.StringSetAsync(ObservationKeys.Alive, Alive, ttl, When.NotExists).WaitAsync(ct);

    public async Task<IReadOnlyList<Guid>> ReadInstanceSetAsync(CancellationToken ct)
    {
        var members = await transactions.Db.SetMembersAsync(ObservationKeys.Instances).WaitAsync(ct).ConfigureAwait(false);
        return [.. members.Select(m => Guid.TryParseExact((string?)m, "N", out var id) ? id : (Guid?)null)
            .Where(id => id is not null).Select(id => id!.Value)];
    }

    public Task RemoveInstanceAsync(Guid instanceId, CancellationToken ct) =>
        transactions.Db.SetRemoveAsync(ObservationKeys.Instances, instanceId.ToString("N")).WaitAsync(ct);

    private async Task ReadPageAsync(List<Guid> page, List<ObservationInstanceScan> scanned, CancellationToken ct)
    {
        if (page.Count == 0) return;
        var batch = transactions.Db.CreateBatch();
        var reads = page.Select(id => batch.HashGetAsync(ObservationKeys.Cur(id), ScanFields)).ToList();
        batch.Execute();
        try
        {
            await Task.WhenAll(reads).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (RedisServerException) when (!ct.IsCancellationRequested)
        {
        }

        for (var i = 0; i < page.Count; i++)
        {
            if (!reads[i].IsCompletedSuccessfully) continue;
            var fields = reads[i].Result;
            if (Array.TrueForAll(fields, f => f.IsNull)) continue;
            var session = ObservationValues.ParseSession((string?)fields[0]);
            scanned.Add(new ObservationInstanceScan(
                page[i],
                (string?)fields[1] ?? string.Empty,
                (string?)fields[2] == "1",
                ObservationValues.TryLong((string?)fields[3], out var closedAt) ? DateTimeOffset.FromUnixTimeMilliseconds(closedAt) : null,
                session ?? Guid.Empty,
                session is null && ObservationValues.TryLong((string?)fields[4], out var reserved)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(reserved)
                    : null));
        }

        page.Clear();
        await Task.Yield();
    }
}
