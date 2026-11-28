using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed class ObservationReads(ObservationTransactions transactions, ILogger logger)
{
    private const string OpenMarker = "open";
    private const string CloseMarker = "close";

    public async Task<IReadOnlyList<ObservationStreamEntry>> ReadEntriesAsync(Guid instanceId, StreamId after, int count,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var entries = await transactions.Db.StreamReadAsync(ObservationKeys.Stream(instanceId), after.ToString(), count)
            .WaitAsync(ct).ConfigureAwait(false);
        return Array.ConvertAll(entries, Decode);
    }

    public async Task<IReadOnlyDictionary<Guid, ObservationRoundRead>> ReadEntriesAsync(
        IReadOnlyList<ObservationReadRequest> reads, CancellationToken ct)
    {
        var results = new Dictionary<Guid, ObservationRoundRead>(reads.Count);
        if (reads.Count == 0) return results;
        var batch = transactions.Db.CreateBatch();
        var pending = new List<(Guid InstanceId, Task<StreamEntry[]> Read)>(reads.Count);
        foreach (var read in reads)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(read.Count);
            pending.Add((read.InstanceId,
                batch.StreamReadAsync(ObservationKeys.Stream(read.InstanceId), read.After.ToString(), read.Count)));
        }

        batch.Execute();
        try
        {
            await Task.WhenAll(pending.Select(p => p.Read)).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        foreach (var (instanceId, read) in pending)
            results[instanceId] = read.IsCompletedSuccessfully
                ? new ObservationRoundRead(Array.ConvertAll(read.Result, Decode), null)
                : new ObservationRoundRead([], read.Exception?.GetBaseException() ?? new TimeoutException(
                    $"The observation stream of workload instance {instanceId} was not read."));
        return results;
    }

    public async Task<ObservationCursorBatch> ReadCursorsAsync(IReadOnlyList<Guid> instanceIds, CancellationToken ct)
    {
        var batch = transactions.Db.CreateBatch();
        var reads = instanceIds.Distinct().ToDictionary(id => id, id => batch.HashGetAllAsync(ObservationKeys.Cur(id)));
        var time = batch.ExecuteAsync("TIME");
        batch.Execute();
        await Task.WhenAll(reads.Values.Cast<Task>().Append(time)).WaitAsync(ct).ConfigureAwait(false);
        var cursors = reads.ToDictionary(r => r.Key,
            r => ObservationValues.ParseCursor(r.Key, ObservationValues.ToFields(r.Value.Result), logger));
        return new ObservationCursorBatch(cursors, DateTimeOffset.FromUnixTimeMilliseconds(ObservationValues.TimeMs(time.Result)));
    }

    public Task<(StreamId LastId, long Length)> ReadStreamEndAsync(Guid instanceId, CancellationToken ct) =>
        transactions.ReadStreamEndAsync(ObservationKeys.Stream(instanceId), ct);

    private static ObservationStreamEntry Decode(StreamEntry entry)
    {
        var id = StreamId.Parse(entry.Id.ToString()!);
        var session = ObservationValues.ParseSession(Text(entry, "s"));
        var hasQ = ObservationValues.TryLong(Text(entry, "q"), out var q);
        var kind = Text(entry, "k") ?? string.Empty;
        var messageId = Text(entry, "m") ?? string.Empty;
        var receivedAt = ObservationValues.Num(Text(entry, "r"));
        var marker = Text(entry, "g");

        if (session is { } s)
        {
            if (marker == OpenMarker)
                return new ObservationStreamEntry(id, ObservationEntryKind.Open, s, 0, kind, messageId, receivedAt,
                    ObservationDrop.None, null, new ObservationMarker(ObservationValues.ParseSession(Text(entry, "prior")) ?? Guid.Empty,
                        ObservationValues.Num(Text(entry, "priorLastQ")), Text(entry, "priorClosed") == "1",
                        Text(entry, "opt") ?? string.Empty, 0));
            if (marker == CloseMarker)
                return new ObservationStreamEntry(id, ObservationEntryKind.Close, s, 0, kind, messageId, receivedAt,
                    ObservationDrop.None, null, new ObservationMarker(Guid.Empty, 0, false, string.Empty,
                        ObservationValues.Num(Text(entry, "last"))));

            var payload = entry["f"];
            if (hasQ && marker is null && !payload.IsNull)
                return new ObservationStreamEntry(id, ObservationEntryKind.Data, s, q, kind, messageId, receivedAt,
                    ObservationDrop.None, (string?)payload, null);
            if (hasQ && DropOf(marker) is { } drop)
                return new ObservationStreamEntry(id, ObservationEntryKind.Data, s, q, kind, messageId, receivedAt, drop, null, null);
        }

        return new ObservationStreamEntry(id, ObservationEntryKind.Data, session ?? Guid.Empty, q, kind, messageId, receivedAt,
            ObservationDrop.None, null, null) { Undecodable = true };
    }

    private static ObservationDrop? DropOf(string? marker) => marker switch
    {
        "too-large" => ObservationDrop.TooLarge,
        "overflow" => ObservationDrop.Overflow,
        "paused" => ObservationDrop.Paused,
        _ => null,
    };

    private static string? Text(StreamEntry entry, string field) => (string?)entry[field];
}
