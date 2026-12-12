using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class RedisTelemetryLastValueStore(
    Lazy<IConnectionMultiplexer> redis,
    ISystemClock clock,
    ILogger<RedisTelemetryLastValueStore> logger,
    DomainMetrics? metrics = null) : ITelemetryLastValueStore
{
    private IConnectionMultiplexer Redis => redis.Value;

    internal static readonly TimeSpan RecordLifetime = TimeSpan.FromDays(1);

    private static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);
    internal TimeSpan OperationTimeout { get; init; } = TimeSpan.FromMilliseconds(500);
    private const int PendingForgetLimit = 4096;

    internal int MaxAdvanceAttempts { get; init; } = 4;

    internal int MaxClaimAttempts { get; init; } = 4;

    internal Func<Task>? BeforeAdvanceRetry { get; init; }

    internal Func<Task>? BeforeClaimRenewal { get; init; }

    private long lastWarningAtTicks = long.MinValue;
    private long unavailableUntilTicks;
    private long untrustedBeforeTicks;
    private readonly ConcurrentDictionary<TelemetrySeriesKey, PendingForget> pendingForget = new();
    private readonly System.Threading.Lock pendingForgetGate = new();

    private readonly record struct PendingForget(long AddedAt, long ReadingAt);

    private readonly string claimToken = Guid.NewGuid().ToString("N");

    public bool ClaimsCopies => true;

    public TimeSpan? RecordRefreshAge => RecordLifetime / 2;

    public async Task<IReadOnlyDictionary<TelemetrySeriesKey, TelemetryLastValue>> ReadAsync(
        IReadOnlyCollection<TelemetrySeriesKey> series, CancellationToken cancellationToken)
    {
        var found = new Dictionary<TelemetrySeriesKey, TelemetryLastValue>(series.Count);
        if (series.Count == 0 || !CanUseRedis("read"))
        {
            return found;
        }

        try
        {
            var database = Redis.GetDatabase();
            var batch = database.CreateBatch();
            var reads = series.Select(key => (key, value: batch.StringGetAsync(RecordKey(key)))).ToArray();
            batch.Execute();
            await Task.WhenAll(reads.Select(r => r.value)).WaitAsync(OperationTimeout, cancellationToken).ConfigureAwait(false);

            foreach (var (key, value) in reads)
            {
                if (TryDecode(value.Result, out var last))
                {
                    found[key] = last;
                }
            }

            await ForgetPendingAsync(database, series, found).ConfigureAwait(false);

            return found;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Failed("read", exception);
            return new Dictionary<TelemetrySeriesKey, TelemetryLastValue>();
        }
    }

    public async Task<IReadOnlySet<TelemetryCopyKey>> ClaimAsync(
        IReadOnlyCollection<TelemetryCopyKey> copies, TimeSpan window, CancellationToken cancellationToken)
    {
        if (copies.Count == 0)
        {
            return new HashSet<TelemetryCopyKey>();
        }

        if (!CanUseRedis("claim"))
        {
            return copies.ToHashSet();
        }

        try
        {
            var database = Redis.GetDatabase();
            var ttl = TimeSpan.FromMilliseconds(Math.Max(1L, (long)window.TotalMilliseconds));
            var outcomes = await Task.WhenAll(copies.Select(copy => ClaimOneAsync(database, CopyKey(copy), ttl)))
                .WaitAsync(OperationTimeout, cancellationToken).ConfigureAwait(false);

            return copies.Where((_, index) => outcomes[index]).ToHashSet();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Failed("claim", exception);
            return copies.ToHashSet();
        }
    }

    public async Task ReleaseAsync(IReadOnlyCollection<TelemetryCopyKey> claims, CancellationToken cancellationToken)
    {
        if (claims.Count == 0 || !CanUseRedis("release"))
        {
            return;
        }

        try
        {
            var database = Redis.GetDatabase();
            var releases = claims.Select(copy => database.StringDeleteAsync(CopyKey(copy), ValueCondition.Equal(claimToken)))
                .ToArray();
            await Task.WhenAll(releases).WaitAsync(OperationTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Failed("release", exception);
        }
    }

    public async Task SettleAsync(IReadOnlyCollection<TelemetryCopyKey> claims, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken)
    {
        if (claims.Count == 0 || !CanUseRedis("settle"))
        {
            return;
        }

        try
        {
            var remaining = expiresAtUtc - clock.UtcNow;
            var database = Redis.GetDatabase();
            var settled = claims.Select(copy => remaining >= TimeSpan.FromMilliseconds(1)
                    ? database.StringSetAsync(CopyKey(copy), claimToken, remaining, ValueCondition.Equal(claimToken))
                    : database.StringDeleteAsync(CopyKey(copy), ValueCondition.Equal(claimToken)))
                .ToArray();
            await Task.WhenAll(settled).WaitAsync(OperationTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Failed("settle", exception);
        }
    }

    public async Task AdvanceAsync(IReadOnlyCollection<TelemetryAdvance> advances, CancellationToken cancellationToken)
    {
        if (advances.Count == 0)
        {
            return;
        }

        if (!CanUseRedis("advance"))
        {
            RememberForgetting(advances);
            return;
        }

        IDatabase? database = null;
        try
        {
            database = Redis.GetDatabase();
            var outcomes = await Task.WhenAll(advances.Select(advance => AdvanceOneAsync(database, advance)))
                .WaitAsync(OperationTimeout, cancellationToken).ConfigureAwait(false);
            var stuck = advances.Where((_, index) => !outcomes[index]).ToArray();
            if (stuck.Length > 0)
            {
                CountFailure("advance");
                RememberForgetting(stuck);
                await ForgetAsync(database, stuck).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Failed("advance", exception);
            RememberForgetting(advances);
            if (database is not null)
            {
                await ForgetAsync(database, advances).ConfigureAwait(false);
            }
        }
    }

    private async Task ForgetAsync(IDatabase database, IReadOnlyCollection<TelemetryAdvance> advances)
    {
        try
        {
            var series = advances.Select(a => a.Series).Distinct().ToArray();
            await Task.WhenAll(series.Select(key => database.KeyDeleteAsync(RecordKey(key))))
                .WaitAsync(OperationTimeout).ConfigureAwait(false);
            foreach (var key in series)
            {
                pendingForget.TryRemove(key, out _);
            }
        }
        catch (Exception exception)
        {
            Failed("forget", exception);
        }
    }

    private void RememberForgetting(IEnumerable<TelemetryAdvance> advances)
    {
        lock (pendingForgetGate)
        {
            var now = clock.UtcNow.UtcTicks;
            PrunePendingForget(now);
            foreach (var advance in advances)
            {
                var entry = new PendingForget(now, advance.Next.WrittenAtUtc.UtcTicks);
                if (pendingForget.TryGetValue(advance.Series, out var existing))
                {
                    entry = entry with { ReadingAt = Math.Max(entry.ReadingAt, existing.ReadingAt) };
                }
                else if (pendingForget.Count >= PendingForgetLimit)
                {
                    var latestReading = pendingForget.Values.Max(p => p.ReadingAt);
                    RaiseUntrustedBefore(Math.Max(now, latestReading) + 1);
                    pendingForget.Clear();
                }

                pendingForget[advance.Series] = entry;
            }
        }
    }

    private async Task ForgetPendingAsync(
        IDatabase database,
        IReadOnlyCollection<TelemetrySeriesKey> requested,
        IDictionary<TelemetrySeriesKey, TelemetryLastValue> found)
    {
        var now = clock.UtcNow.UtcTicks;
        PrunePendingForget(now);
        var pending = requested.Where(pendingForget.ContainsKey).Distinct().ToArray();
        var untrustedBefore = Interlocked.Read(ref untrustedBeforeTicks);
        if (untrustedBefore > 0 && now - untrustedBefore > RecordLifetime.Ticks)
        {
            untrustedBefore = 0;
        }

        var expiredByOverflow = untrustedBefore == 0
            ? []
            : requested.Where(key => found.TryGetValue(key, out var value) && value.WrittenAtUtc.UtcTicks < untrustedBefore)
                .Distinct().ToArray();
        var toForget = pending.Concat(expiredByOverflow).Distinct().ToArray();
        foreach (var key in toForget)
        {
            found.Remove(key);
        }

        if (toForget.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(toForget.Select(key => database.KeyDeleteAsync(RecordKey(key))))
                .WaitAsync(OperationTimeout).ConfigureAwait(false);
            foreach (var key in toForget)
            {
                pendingForget.TryRemove(key, out _);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Failed("forget", exception);
        }
    }

    private void PrunePendingForget(long now)
    {
        if (pendingForget.IsEmpty)
        {
            return;
        }

        lock (pendingForgetGate)
        {
            foreach (var (key, pending) in pendingForget)
            {
                if (now - pending.AddedAt > RecordLifetime.Ticks)
                {
                    pendingForget.TryRemove(key, out _);
                }
            }
        }
    }

    private void RaiseUntrustedBefore(long ticks)
    {
        var current = Interlocked.Read(ref untrustedBeforeTicks);
        while (ticks > current)
        {
            var observed = Interlocked.CompareExchange(ref untrustedBeforeTicks, ticks, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }

    private async Task<bool> ClaimOneAsync(IDatabase database, RedisKey key, TimeSpan ttl)
    {
        for (var attempt = 0; attempt < MaxClaimAttempts; attempt++)
        {
            var holder = await database.StringSetAndGetAsync(key, claimToken, ttl, keepTtl: false, When.NotExists, CommandFlags.None)
                .WaitAsync(OperationTimeout).ConfigureAwait(false);
            if (holder.IsNull)
            {
                return true;
            }

            if (holder != claimToken)
            {
                return false;
            }

            if (BeforeClaimRenewal is { } interleave)
            {
                await interleave().ConfigureAwait(false);
            }

            if (await database.StringSetAsync(key, claimToken, ttl, ValueCondition.Equal(claimToken))
                    .WaitAsync(OperationTimeout).ConfigureAwait(false))
            {
                return true;
            }
        }

        CountFailure("claim");
        return true;
    }

    private async Task<bool> AdvanceOneAsync(IDatabase database, TelemetryAdvance advance)
    {
        var key = RecordKey(advance.Series);
        var next = Encode(advance.Next);
        var expected = EncodeExpected(advance.Expected);

        for (var attempt = 0; attempt < MaxAdvanceAttempts; attempt++)
        {
            if (attempt > 0)
            {
                if (BeforeAdvanceRetry is { } interleave)
                {
                    await interleave().ConfigureAwait(false);
                }

                expected = await database.StringGetAsync(key).WaitAsync(OperationTimeout).ConfigureAwait(false);
                if (expected.IsNull)
                {
                    return true;
                }
            }

            if (TryDecode(expected, out var stored) && stored.RecordedAtUtc > advance.Next.RecordedAtUtc)
            {
                return true;
            }

            var condition = ConditionFor(expected);
            if (await database.StringSetAsync(key, next, RecordLifetime, condition).WaitAsync(OperationTimeout).ConfigureAwait(false))
            {
                return true;
            }

            LogTelemetryAdvanceRetried(logger, advance.Series);
        }

        return false;
    }

    private static RedisValue EncodeExpected(TelemetryLastValue? expected) =>
        expected is { } known ? Encode(known) : RedisValue.Null;

    private static ValueCondition ConditionFor(RedisValue expected) =>
        expected.IsNull ? ValueCondition.NotExists : ValueCondition.Equal(expected);

    private bool CanUseRedis(string operation)
    {
        if (clock.UtcNow.UtcTicks < Interlocked.Read(ref unavailableUntilTicks))
        {
            metrics?.RecordTelemetryDedupStoreFailure(operation);
            return false;
        }

        try
        {
            if (Redis.IsConnected)
            {
                return true;
            }
        }
        catch (Exception exception)
        {
            Failed(operation, exception);
            return false;
        }

        Failed(operation, null);
        return false;
    }

    private void Failed(string operation, Exception? exception)
    {
        CountFailure(operation);
        var now = clock.UtcNow.UtcTicks;
        Interlocked.Exchange(ref unavailableUntilTicks, now + FailureBackoff.Ticks);
        var last = Interlocked.Read(ref lastWarningAtTicks);
        if (last != long.MinValue && now - last < WarningInterval.Ticks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref lastWarningAtTicks, now, last) == last)
        {
            logger.LogWarning(exception,
                "The telemetry store failed to {Operation}; ingest is continuing without shared telemetry deduplication for {Interval}.",
                operation, FailureBackoff);
        }
    }

    private void CountFailure(string operation) => metrics?.RecordTelemetryDedupStoreFailure(operation);

    internal static RedisKey RecordKey(TelemetrySeriesKey series) =>
        $"telemetry:last:{series.DeviceSourceId:N}:{series.MetricName}";

    private static RedisKey CopyKey(TelemetryCopyKey copy)
    {
        var name = Encoding.UTF8.GetBytes($"{copy.Series.MetricName}\0{copy.Predecessor}\0{copy.Value}");
        return $"telemetry:copy:{copy.Series.DeviceSourceId:N}:{Convert.ToHexString(SHA256.HashData(name), 0, 16)}";
    }

    private static string Encode(TelemetryLastValue value) =>
        value.RefreshedAtUtc is { } refreshed
            ? $"{value.RecordedAtUtc.UtcTicks.ToString(CultureInfo.InvariantCulture)}|{refreshed.UtcTicks.ToString(CultureInfo.InvariantCulture)}|{value.Value}"
            : $"{value.RecordedAtUtc.UtcTicks.ToString(CultureInfo.InvariantCulture)}|{value.Value}";

    private static bool TryDecode(RedisValue stored, out TelemetryLastValue value)
    {
        value = default;
        if (stored.IsNull)
        {
            return false;
        }

        var text = ((string)stored)!;
        var separator = text.IndexOf('|');
        if (separator <= 0
            || !long.TryParse(text.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks > DateTimeOffset.MaxValue.UtcTicks)
        {
            return false;
        }

        var rest = text[(separator + 1)..];
        var second = rest.IndexOf('|');
        DateTimeOffset? refreshed = null;
        if (second > 0
            && long.TryParse(rest.AsSpan(0, second), NumberStyles.None, CultureInfo.InvariantCulture, out var refreshTicks)
            && refreshTicks <= DateTimeOffset.MaxValue.UtcTicks)
        {
            refreshed = new DateTimeOffset(refreshTicks, TimeSpan.Zero);
            rest = rest[(second + 1)..];
        }

        value = new TelemetryLastValue(rest, new DateTimeOffset(ticks, TimeSpan.Zero), refreshed);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Telemetry last value for {Series} changed while advancing; retrying.")]
    private static partial void LogTelemetryAdvanceRetried(ILogger logger, TelemetrySeriesKey series);
}
