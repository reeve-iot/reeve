using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class HistoryWriter : IAfterSiloStop, IDisposable
{
    internal const int MaxRows = 50_000;
    internal const int RowsPerStatement = 5_000;

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private readonly IHistoryStore store;
    private readonly TelemetryLastValues lastValues;
    private readonly ILogger<HistoryWriter> logger;
    private readonly DomainMetrics? metrics;
    private readonly Lock gate = new();
    private readonly List<HistoryRow> held = [];
    private readonly ITimer timer;
    private Task<Exception?>? running;
    private bool armed;
    private bool failing;
    private bool refusing;
    private bool disposed;

    public HistoryWriter(
        IHistoryStore store, TelemetryLastValues lastValues, TimeProvider time, ILogger<HistoryWriter> logger, DomainMetrics? metrics = null)
    {
        this.store = store;
        this.lastValues = lastValues;
        this.logger = logger;
        this.metrics = metrics;
        timer = time.CreateTimer(_ => OnDue(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal Task Writing
    {
        get
        {
            lock (gate)
            {
                return running ?? Task.CompletedTask;
            }
        }
    }

    public void Offer(IReadOnlyList<HistoryRow> rows, IReadOnlyDictionary<TelemetrySeriesKey, TelemetryLastValue> advances)
    {
        if (rows.Count == 0)
        {
            return;
        }

        lock (gate)
        {
            if (held.Count >= MaxRows)
            {
                Refuse(rows.Count);
                return;
            }

            held.AddRange(rows);
            lastValues.Advance(advances);
            ArmIfWaiting();
        }
    }

    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task<Exception?> pass;
            bool own;
            lock (gate)
            {
                if (running is null && held.Count == 0)
                {
                    return;
                }

                own = running is null;
                pass = running ?? StartPass(cancellationToken);
            }

            if (await pass.WaitAsync(cancellationToken).ConfigureAwait(false) is { } failure && own)
            {
                ExceptionDispatchInfo.Throw(failure);
            }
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
            LogNotStoredAtStop(logger, exception, Count);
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

    private int Count
    {
        get
        {
            lock (gate)
            {
                return held.Count;
            }
        }
    }

    private void OnDue()
    {
        lock (gate)
        {
            armed = false;
            if (!disposed && running is null && held.Count > 0)
            {
                StartPass(CancellationToken.None);
            }
        }
    }

    private Task<Exception?> StartPass(CancellationToken cancellationToken)
    {
        var pass = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        running = pass.Task;
        _ = PassAsync(pass, held.Count, cancellationToken);
        return pass.Task;
    }

    private async Task PassAsync(TaskCompletionSource<Exception?> pass, int waiting, CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        Exception? failure = null;
        try
        {
            while (waiting > 0)
            {
                var rows = Next(Math.Min(waiting, RowsPerStatement));
                await StoreAsync(rows, cancellationToken).ConfigureAwait(false);
                Forget(rows.Length);
                waiting -= rows.Length;
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        lock (gate)
        {
            Report(failure, cancellationToken);
            running = null;
            ArmIfWaiting();
        }

        pass.SetResult(failure);
    }

    private HistoryRow[] Next(int count)
    {
        lock (gate)
        {
            return [.. held.Take(count)];
        }
    }

    private void Forget(int stored)
    {
        lock (gate)
        {
            held.RemoveRange(0, stored);
            refusing = false;
        }
    }

    private async Task StoreAsync(ArraySegment<HistoryRow> rows, CancellationToken cancellationToken)
    {
        try
        {
            await store.AppendAsync(rows, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (RejectedData.In(exception))
        {
            if (rows.Count == 1)
            {
                Drop(rows[0], exception);
                return;
            }

            var half = rows.Count / 2;
            await StoreAsync(rows[..half], cancellationToken).ConfigureAwait(false);
            await StoreAsync(rows[half..], cancellationToken).ConfigureAwait(false);
        }
    }

    private void Drop(HistoryRow row, Exception exception)
    {
        metrics?.RecordDeviceIngestQueueDropped("history", "rejected");
        switch (row)
        {
            case HistoryRow.Reading reading:
                lastValues.Forget([reading.Series.DeviceSourceId]);
                LogReadingRejected(logger, exception, reading.Series.MetricName, reading.Sample.LogicalDeviceId);
                break;
            case HistoryRow.Change change:
                LogChangeRejected(logger, exception, change.Event.StateProperty, change.Event.LogicalDeviceId);
                break;
        }
    }

    private void Refuse(int count)
    {
        metrics?.RecordDeviceIngestQueueDropped("history", "budget", count);
        if (!refusing)
        {
            refusing = true;
            LogRefusing(logger, MaxRows);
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

    private void ArmIfWaiting()
    {
        if (!armed && !disposed && running is null && held.Count > 0)
        {
            armed = true;
            timer.Change(Interval, Timeout.InfiniteTimeSpan);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Storing device history failed; it is held and tried again every second.")]
    private static partial void LogWriteFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Storing device history works again.")]
    private static partial void LogWritingAgain(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Limit} rows of device history wait for the database; new ones are dropped until it takes some.")]
    private static partial void LogRefusing(ILogger logger, int limit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A reading of {Metric} of device {DeviceId} was dropped: the database rejected it.")]
    private static partial void LogReadingRejected(ILogger logger, Exception exception, string metric, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A change of {Property} of device {DeviceId} was dropped from its history: the database rejected it.")]
    private static partial void LogChangeRejected(ILogger logger, Exception exception, string property, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} row(s) of device history were not stored before the replica stopped.")]
    private static partial void LogNotStoredAtStop(ILogger logger, Exception exception, int count);
}
