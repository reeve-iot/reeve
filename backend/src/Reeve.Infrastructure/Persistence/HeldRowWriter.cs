using System.Runtime.ExceptionServices;
using Npgsql;
using NpgsqlTypes;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Persistence;

internal enum HeldRowResult
{
    Written,
    Refused,
}

internal readonly record struct HeldRow<TRow>(TRow Row, bool ValueStored);

internal static class HeldRowTimings
{
    public static readonly TimeSpan ChangeWindow = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan TimeOnlyInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan ShortestArm = TimeSpan.FromMilliseconds(1);
}

internal abstract class HeldRowWriter<TKey, TRow> : IAfterSiloStop, IDisposable
    where TKey : notnull
    where TRow : class
{
    private readonly TimeProvider time;
    private readonly long origin;
    private readonly Lock gate = new();
    private readonly Dictionary<TKey, Entry> entries = [];
    private readonly ITimer timer;
    private TaskCompletionSource? running;
    private TimeSpan? armedFor;
    private bool failing;
    private bool disposed;

    protected HeldRowWriter(TimeProvider time)
    {
        this.time = time;
        origin = time.GetTimestamp();
        timer = time.CreateTimer(_ => OnDue(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private TimeSpan Now => time.GetElapsedTime(origin);

    public Task Writing
    {
        get
        {
            lock (gate)
            {
                return running?.Task ?? Task.CompletedTask;
            }
        }
    }

    public void Offer(TRow row, bool changed)
    {
        lock (gate)
        {
            var key = KeyOf(row);
            if (!entries.TryGetValue(key, out var entry))
            {
                entry = new Entry();
                entries.Add(key, entry);
            }

            var newest = Math.Max(VersionOrNone(entry.Held), VersionOrNone(entry.InFlight));
            if (VersionOf(row) <= newest)
            {
                OnNotNewer(row);
                return;
            }

            var now = Now;
            entry.Held = row;
            if (!changed)
            {
                entry.DueAt ??= entry.SettledAt + HeldRowTimings.TimeOnlyInterval is { } later && later > now ? later : now + HeldRowTimings.ChangeWindow;
            }
            else if (!entry.Changed)
            {
                entry.ValueStored = false;
                var soon = now + HeldRowTimings.ChangeWindow;
                entry.DueAt = entry.DueAt is { } due && due < soon ? due : soon;
                entry.Changed = true;
            }

            if (running is null && entry.DueAt is { } next && (armedFor is not { } armed || next < armed))
            {
                Arm(next, now);
            }
        }
    }

    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task? busy = null;
            Taken[] batch = [];
            lock (gate)
            {
                if (running is not null)
                {
                    busy = running.Task;
                }
                else
                {
                    batch = Take(Now, everything: true);
                    if (batch.Length == 0)
                    {
                        return;
                    }

                    running = NewPass();
                }
            }

            if (busy is not null)
            {
                await busy.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (await PassAsync(batch, cancellationToken).ConfigureAwait(false) is { } failure)
            {
                ExceptionDispatchInfo.Throw(failure);
            }

            return;
        }
    }

    public async Task AfterSiloStopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var unwritten = UnwrittenRows().Count;
            if (unwritten > 0)
            {
                OnNotStoredAtStop(exception, unwritten);
            }
        }
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }

        lock (gate)
        {
            disposed = true;
            timer.Dispose();
        }
    }

    protected IReadOnlyList<TRow> UnwrittenRows()
    {
        lock (gate)
        {
            return entries.Values.Select(entry => entry.Held ?? entry.InFlight).OfType<TRow>().ToArray();
        }
    }

    protected static NpgsqlParameter ArrayParameter(string name, NpgsqlDbType elementType, object values) =>
        new(name, NpgsqlDbType.Array | elementType) { Value = values };

    protected abstract TKey KeyOf(TRow row);

    protected abstract long VersionOf(TRow row);

    protected abstract Task<IReadOnlyDictionary<TKey, HeldRowResult>> StoreAsync(
        IReadOnlyList<HeldRow<TRow>> rows, CancellationToken cancellationToken);

    protected abstract void OnNotNewer(TRow row);

    protected abstract void OnRefused(TRow row);

    protected abstract void OnRejected(TRow row, Exception exception);

    protected abstract void OnGone(TRow row);

    protected abstract void OnWriteFailed(Exception exception);

    protected abstract void OnWritingAgain();

    protected abstract void OnNotStoredAtStop(Exception exception, int count);

    private static TaskCompletionSource NewPass() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private long VersionOrNone(TRow? row) => row is null ? long.MinValue : VersionOf(row);

    private void OnDue()
    {
        Taken[] batch;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            armedFor = null;
            if (running is not null)
            {
                return;
            }

            var now = Now;
            if (!entries.Values.Any(entry => entry.Held is not null && entry.DueAt <= now))
            {
                ArmEarliest(now);
                return;
            }

            batch = Take(now, everything: false);
            running = NewPass();
        }

        _ = PassAsync(batch, CancellationToken.None);
    }

    private Taken[] Take(TimeSpan now, bool everything)
    {
        var batch = new List<Taken>();
        List<TKey>? idle = null;
        foreach (var (key, entry) in entries)
        {
            if (entry.Held is { } held)
            {
                if (everything || entry.Changed || entry.DueAt <= now)
                {
                    batch.Add(new Taken(entry, held, entry.Changed, entry.ValueStored));
                    entry.InFlight = held;
                    entry.Held = null;
                    entry.Changed = false;
                    entry.DueAt = null;
                }
            }
            else if (entry.InFlight is null && entry.ValueStored && now - entry.SettledAt > HeldRowTimings.TimeOnlyInterval)
            {
                (idle ??= []).Add(key);
            }
        }

        idle?.ForEach(key => entries.Remove(key));
        return [.. batch];
    }

    private async Task<Exception?> PassAsync(Taken[] batch, CancellationToken cancellationToken)
    {
        var round = new Round();
        try
        {
            await StoreBatchAsync(batch, round, cancellationToken).ConfigureAwait(false);
            round.Settled = batch.Length;
        }
        catch (Exception exception) when (RejectedData.In(exception))
        {
            await StoreOneByOneAsync(batch, round, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            round.Failure = exception;
        }

        TaskCompletionSource pass;
        List<Action> reports;
        lock (gate)
        {
            var now = Now;
            reports = Confirm(batch[..round.Settled], round, now);
            Keep(batch[round.Settled..], now);
            Report(round.Failure, cancellationToken);
            pass = running!;
            running = null;
            if (!disposed)
            {
                ArmEarliest(now);
            }
        }

        reports.ForEach(report => report());
        pass.SetResult();
        return round.Failure;
    }

    private async Task StoreOneByOneAsync(Taken[] batch, Round round, CancellationToken cancellationToken)
    {
        foreach (var taken in batch)
        {
            try
            {
                await StoreBatchAsync([taken], round, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (RejectedData.In(exception))
            {
                round.Rejected.Add(KeyOf(taken.Row), exception);
            }
            catch (Exception exception)
            {
                round.Failure = exception;
                return;
            }

            round.Settled++;
        }
    }

    private async Task StoreBatchAsync(Taken[] batch, Round round, CancellationToken cancellationToken)
    {
        var results = await StoreAsync(
            [.. batch.Select(taken => new HeldRow<TRow>(taken.Row, taken.ValueStored))], cancellationToken).ConfigureAwait(false);
        foreach (var (key, result) in results)
        {
            round.Results.Add(key, result);
        }
    }

    private List<Action> Confirm(Taken[] settled, Round round, TimeSpan now)
    {
        var reports = new List<Action>();
        foreach (var (entry, row, _, _) in settled)
        {
            entry.InFlight = null;
            entry.ValueStored = false;
            var key = KeyOf(row);
            if (round.Rejected.TryGetValue(key, out var rejection))
            {
                reports.Add(() => OnRejected(row, rejection));
            }
            else if (!round.Results.TryGetValue(key, out var result))
            {
                reports.Add(() => OnGone(row));
                if (entry.Held is null)
                {
                    entries.Remove(key);
                }

                continue;
            }
            else if (result == HeldRowResult.Refused)
            {
                reports.Add(() => OnRefused(row));
            }
            else
            {
                entry.ValueStored = !entry.Changed;
            }

            entry.SettledAt = now;
            if (entry.Held is not null && !entry.Changed)
            {
                entry.DueAt = now + HeldRowTimings.TimeOnlyInterval;
            }
        }

        return reports;
    }

    private static void Keep(Taken[] batch, TimeSpan now)
    {
        foreach (var (entry, row, changed, _) in batch)
        {
            entry.InFlight = null;
            entry.Held ??= row;
            entry.Changed |= changed;
            entry.DueAt = now + HeldRowTimings.ChangeWindow;
        }
    }

    private void Report(Exception? failure, CancellationToken cancellationToken)
    {
        if (failure is null)
        {
            if (failing)
            {
                failing = false;
                OnWritingAgain();
            }
        }
        else if (!failing && !cancellationToken.IsCancellationRequested)
        {
            failing = true;
            OnWriteFailed(failure);
        }
    }

    private void ArmEarliest(TimeSpan now)
    {
        TimeSpan? earliest = null;
        foreach (var entry in entries.Values)
        {
            if (entry.Held is not null && entry.DueAt is { } due && (earliest is not { } found || due < found))
            {
                earliest = due;
            }
        }

        if (earliest is { } next)
        {
            Arm(next, now);
        }
        else
        {
            armedFor = null;
            timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private void Arm(TimeSpan due, TimeSpan now)
    {
        armedFor = due;
        var wait = TimeSpan.FromMilliseconds(Math.Ceiling((due - now).TotalMilliseconds));
        timer.Change(wait > HeldRowTimings.ShortestArm ? wait : HeldRowTimings.ShortestArm, Timeout.InfiniteTimeSpan);
    }

    private sealed class Entry
    {
        public TRow? Held { get; set; }

        public TRow? InFlight { get; set; }

        public bool Changed { get; set; }

        public bool ValueStored { get; set; } = true;

        public TimeSpan? DueAt { get; set; }

        public TimeSpan? SettledAt { get; set; }
    }

    private readonly record struct Taken(Entry Entry, TRow Row, bool Changed, bool ValueStored);

    private sealed class Round
    {
        public Dictionary<TKey, HeldRowResult> Results { get; } = [];

        public Dictionary<TKey, Exception> Rejected { get; } = [];

        public int Settled { get; set; }

        public Exception? Failure { get; set; }
    }
}
