using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Devices.Grains;

internal sealed partial class DeviceStateWriter : IAfterSiloStop, IDisposable
{
    private const string WriteSql = """
        WITH reported AS (
            SELECT * FROM unnest(@source, @device, @raw, @typed, @captured, @observed, @version)
                AS r(device_source_id, logical_device_id, raw_payload_json, typed_state_json, captured_at, observed_at, state_version)
        ), owned AS (
            SELECT reported.* FROM reported
            JOIN core.device_sources source
              ON source."Id" = reported.device_source_id AND source."LogicalDeviceId" = reported.logical_device_id
        ), written AS (
            INSERT INTO core.device_current_states
                (device_source_id, raw_payload_json, typed_state_json, "CapturedAtUtc", "LastSeenAtUtc", source_observed_at_utc, state_version)
            SELECT device_source_id, raw_payload_json, typed_state_json, captured_at, captured_at, observed_at, state_version
            FROM owned
            ORDER BY device_source_id
                ON CONFLICT (device_source_id) DO UPDATE SET
                raw_payload_json = EXCLUDED.raw_payload_json,
                typed_state_json = EXCLUDED.typed_state_json,
                "CapturedAtUtc" = EXCLUDED."CapturedAtUtc",
                "LastSeenAtUtc" = EXCLUDED."LastSeenAtUtc",
                source_observed_at_utc = EXCLUDED.source_observed_at_utc,
                state_version = EXCLUDED.state_version
            WHERE EXCLUDED.state_version > core.device_current_states.state_version
            RETURNING device_source_id
        )
        SELECT owned.device_source_id AS "SourceId", owned.logical_device_id AS "LogicalDeviceId",
            written.device_source_id IS NOT NULL AS "Written"
        FROM owned
        LEFT JOIN written ON written.device_source_id = owned.device_source_id
        """;

    private static readonly TimeSpan ChangeWindow = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan TimeOnlyInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ShortestArm = TimeSpan.FromMilliseconds(1);

    private readonly IServiceScopeFactory scopes;
    private readonly TimeProvider time;
    private readonly ILogger<DeviceStateWriter> logger;
    private readonly long origin;
    private readonly Lock gate = new();
    private readonly Dictionary<(Guid SourceId, Guid LogicalDeviceId), Entry> entries = [];
    private readonly ITimer timer;
    private TaskCompletionSource? running;
    private TimeSpan? armedFor;
    private bool failing;
    private bool disposed;

    public DeviceStateWriter(IServiceScopeFactory scopes, TimeProvider time, ILogger<DeviceStateWriter> logger)
    {
        this.scopes = scopes;
        this.time = time;
        this.logger = logger;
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

    public void Offer(DeviceStateRow row, bool changed)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(KeyOf(row), out var entry))
            {
                entries.Add(KeyOf(row), entry = new Entry());
            }

            var newest = Math.Max(entry.Held?.StateVersion ?? long.MinValue, entry.InFlight?.StateVersion ?? long.MinValue);
            if (row.StateVersion <= newest)
            {
                LogNotNewer(logger, row.SourceId, row.LogicalDeviceId, row.StateVersion);
                return;
            }

            var now = Now;
            entry.Held = row;
            if (!changed)
            {
                entry.DueAt ??= entry.SettledAt + TimeOnlyInterval is { } later && later > now ? later : now + ChangeWindow;
            }
            else if (!entry.Changed)
            {
                var soon = now + ChangeWindow;
                entry.DueAt = entry.DueAt is { } due && due < soon ? due : soon;
                entry.Changed = true;
            }

            if (running is null && entry.DueAt is { } next && (armedFor is not { } armed || next < armed))
            {
                Arm(next, now);
            }
        }
    }

    public bool TryGetUnwritten(Guid sourceId, Guid logicalDeviceId, [NotNullWhen(true)] out DeviceStateRow? row)
    {
        lock (gate)
        {
            row = entries.TryGetValue((sourceId, logicalDeviceId), out var entry) ? entry.Held ?? entry.InFlight : null;
            return row is not null;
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
            int unwritten;
            lock (gate)
            {
                unwritten = entries.Values.Count(entry => entry.Held is not null || entry.InFlight is not null);
            }

            if (unwritten > 0)
            {
                LogNotStoredAtStop(logger, exception, unwritten);
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            timer.Dispose();
        }
    }

    private static (Guid SourceId, Guid LogicalDeviceId) KeyOf(DeviceStateRow row) => (row.SourceId, row.LogicalDeviceId);

    private static TaskCompletionSource NewPass() => new(TaskCreationOptions.RunContinuationsAsynchronously);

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
        List<(Guid, Guid)>? idle = null;
        foreach (var (key, entry) in entries)
        {
            if (entry.Held is { } held)
            {
                if (everything || entry.Changed || entry.DueAt <= now)
                {
                    batch.Add(new Taken(entry, held, entry.Changed));
                    entry.InFlight = held;
                    entry.Held = null;
                    entry.Changed = false;
                    entry.DueAt = null;
                }
            }
            else if (entry.InFlight is null && now - entry.SettledAt > TimeOnlyInterval)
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
            await StoreAsync(batch, round, cancellationToken).ConfigureAwait(false);
            round.Settled = batch.Length;
        }
        catch (Exception exception) when (DeviceIngestQueue.RejectsData(exception))
        {
            await StoreOneByOneAsync(batch, round, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            round.Failure = exception;
        }

        TaskCompletionSource pass;
        lock (gate)
        {
            var now = Now;
            Confirm(batch[..round.Settled], round, now);
            Keep(batch[round.Settled..], now);
            Report(round.Failure, cancellationToken);
            pass = running!;
            running = null;
            if (!disposed)
            {
                ArmEarliest(now);
            }
        }

        pass.SetResult();
        return round.Failure;
    }

    private async Task StoreOneByOneAsync(Taken[] batch, Round round, CancellationToken cancellationToken)
    {
        foreach (var taken in batch)
        {
            try
            {
                await StoreAsync([taken], round, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (DeviceIngestQueue.RejectsData(exception))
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

    private async Task StoreAsync(Taken[] batch, Round round, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        object[] parameters =
        [
            Column("source", NpgsqlDbType.Uuid, batch.Select(taken => taken.Row.SourceId).ToArray()),
            Column("device", NpgsqlDbType.Uuid, batch.Select(taken => taken.Row.LogicalDeviceId).ToArray()),
            Column("raw", NpgsqlDbType.Jsonb, batch.Select(taken => taken.Row.RawPayloadJson).ToArray()),
            Column("typed", NpgsqlDbType.Jsonb, batch.Select(taken => taken.Row.TypedStateJson).ToArray()),
            Column("captured", NpgsqlDbType.TimestampTz, batch.Select(taken => taken.Row.CapturedAtUtc.ToUniversalTime()).ToArray()),
            Column("observed", NpgsqlDbType.TimestampTz, batch.Select(taken => taken.Row.ObservedAtUtc?.ToUniversalTime()).ToArray()),
            Column("version", NpgsqlDbType.Bigint, batch.Select(taken => taken.Row.StateVersion).ToArray()),
        ];
        var outcomes = await database.Database.SqlQueryRaw<WriteOutcome>(WriteSql, parameters)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var outcome in outcomes)
        {
            round.Written.Add((outcome.SourceId, outcome.LogicalDeviceId), outcome.Written);
        }
    }

    private void Confirm(Taken[] settled, Round round, TimeSpan now)
    {
        foreach (var (entry, row, _) in settled)
        {
            entry.InFlight = null;
            if (round.Rejected.TryGetValue(KeyOf(row), out var rejection))
            {
                LogRejected(logger, rejection, row.SourceId, row.LogicalDeviceId);
            }
            else if (!round.Written.TryGetValue(KeyOf(row), out var written))
            {
                LogLeftDevice(logger, row.SourceId, row.LogicalDeviceId);
                if (entry.Held is null)
                {
                    entries.Remove(KeyOf(row));
                }

                continue;
            }
            else if (!written)
            {
                LogRefused(logger, row.SourceId, row.LogicalDeviceId, row.StateVersion);
            }

            entry.SettledAt = now;
            if (entry.Held is not null && !entry.Changed)
            {
                entry.DueAt = now + TimeOnlyInterval;
            }
        }
    }

    private static void Keep(Taken[] batch, TimeSpan now)
    {
        foreach (var (entry, row, changed) in batch)
        {
            entry.InFlight = null;
            entry.Held ??= row;
            entry.Changed |= changed;
            entry.DueAt = now + ChangeWindow;
        }
    }

    private void Report(Exception? failure, CancellationToken cancellationToken)
    {
        if (failure is null)
        {
            if (failing)
            {
                failing = false;
                LogWritingAgain(logger);
            }
        }
        else if (!failing && !cancellationToken.IsCancellationRequested)
        {
            failing = true;
            LogWriteFailed(logger, failure);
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
        timer.Change(wait > ShortestArm ? wait : ShortestArm, Timeout.InfiniteTimeSpan);
    }

    private static NpgsqlParameter Column(string name, NpgsqlDbType elementType, object values) =>
        new(name, NpgsqlDbType.Array | elementType) { Value = values };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The state of source {SourceId} of device {DeviceId} with version {Version} was refused by the stored version.")]
    private static partial void LogRefused(ILogger logger, Guid sourceId, Guid deviceId, long version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The state of source {SourceId} of device {DeviceId} with version {Version} is not newer than the one already held.")]
    private static partial void LogNotNewer(ILogger logger, Guid sourceId, Guid deviceId, long version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A state of source {SourceId} of device {DeviceId} was dropped: the database rejected it.")]
    private static partial void LogRejected(ILogger logger, Exception exception, Guid sourceId, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A state of source {SourceId} was dropped: the source no longer belongs to device {DeviceId}.")]
    private static partial void LogLeftDevice(ILogger logger, Guid sourceId, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Storing device states failed; they are held and tried again.")]
    private static partial void LogWriteFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Storing device states works again.")]
    private static partial void LogWritingAgain(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} device state(s) were not stored before the replica stopped.")]
    private static partial void LogNotStoredAtStop(ILogger logger, Exception exception, int count);

    private sealed class Entry
    {
        public DeviceStateRow? Held { get; set; }

        public DeviceStateRow? InFlight { get; set; }

        public bool Changed { get; set; }

        public TimeSpan? DueAt { get; set; }

        public TimeSpan? SettledAt { get; set; }
    }

    private readonly record struct Taken(Entry Entry, DeviceStateRow Row, bool Changed);

    private sealed class Round
    {
        public Dictionary<(Guid, Guid), bool> Written { get; } = [];

        public Dictionary<(Guid, Guid), Exception> Rejected { get; } = [];

        public int Settled { get; set; }

        public Exception? Failure { get; set; }
    }

    private sealed class WriteOutcome
    {
        public Guid SourceId { get; set; }

        public Guid LogicalDeviceId { get; set; }

        public bool Written { get; set; }
    }
}
