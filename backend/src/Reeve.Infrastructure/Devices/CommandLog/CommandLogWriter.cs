using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.CommandLog;

public sealed partial class CommandLogWriter : IAfterSiloStop, IDisposable
{
    internal const int Capacity = 10_000;

    private static readonly TimeSpan PassDelay = TimeSpan.FromSeconds(1);

    private readonly ICommandLogStore store;
    private readonly ILogger<CommandLogWriter> logger;
    private readonly ITimer timer;
    private readonly Lock gate = new();
    private readonly List<DeviceCommandLog> waiting = [];
    private readonly SemaphoreSlim passing = new(1, 1);
    private long unreportedDrops;
    private long totalDrops;
    private bool armed;
    private bool failing;
    private bool disposed;

    public CommandLogWriter(ICommandLogStore store, TimeProvider time, ILogger<CommandLogWriter> logger)
    {
        this.store = store;
        this.logger = logger;
        timer = time.CreateTimer(_ => OnDue(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public void Add(DeviceCommandLog row)
    {
        lock (gate)
        {
            if (waiting.Count < Capacity)
            {
                waiting.Add(row);
            }
            else
            {
                unreportedDrops++;
                totalDrops++;
            }

            Arm();
        }
    }

    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        await passing.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (await PassAsync(cancellationToken).ConfigureAwait(false) is { } failure)
        {
            ExceptionDispatchInfo.Throw(failure);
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
            int lost;
            lock (gate)
            {
                lost = waiting.Count;
            }

            if (lost > 0)
            {
                LogNotStoredAtStop(logger, exception, lost);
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

    private void Arm()
    {
        if (!armed && !disposed)
        {
            armed = true;
            timer.Change(PassDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnDue()
    {
        lock (gate)
        {
            armed = false;
            if (disposed)
            {
                return;
            }
        }

        if (passing.Wait(0))
        {
            _ = PassAsync(CancellationToken.None);
        }
    }

    private async Task<Exception?> PassAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await StoreWaitingAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReportDrops();
            passing.Release();
            lock (gate)
            {
                if (waiting.Count > 0)
                {
                    Arm();
                }
            }
        }
    }

    private async Task<Exception?> StoreWaitingAsync(CancellationToken cancellationToken)
    {
        DeviceCommandLog[] batch;
        lock (gate)
        {
            batch = [.. waiting];
        }

        if (batch.Length == 0)
        {
            return null;
        }

        var settled = 0;
        Exception? failure = null;
        try
        {
            await store.StoreAsync(batch, cancellationToken).ConfigureAwait(false);
            settled = batch.Length;
        }
        catch (Exception exception) when (RejectedData.In(exception))
        {
            (settled, failure) = await StoreOneByOneAsync(batch, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        lock (gate)
        {
            waiting.RemoveRange(0, settled);
        }

        Report(failure, cancellationToken);
        return failure;
    }

    private async Task<(int Settled, Exception? Failure)> StoreOneByOneAsync(
        DeviceCommandLog[] batch, CancellationToken cancellationToken)
    {
        for (var index = 0; index < batch.Length; index++)
        {
            var row = batch[index];
            try
            {
                await store.StoreAsync([row], cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (RejectedData.In(exception))
            {
                LogRejected(logger, exception, row.Id, row.LogicalDeviceId);
            }
            catch (Exception exception)
            {
                return (index, exception);
            }
        }

        return (batch.Length, null);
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

    private void ReportDrops()
    {
        long dropped;
        long total;
        lock (gate)
        {
            (dropped, total) = (unreportedDrops, totalDrops);
            unreportedDrops = 0;
        }

        if (dropped > 0)
        {
            LogDropped(logger, dropped, total);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The command log is full: {Dropped} command log row(s) were dropped, {Total} since the start.")]
    private static partial void LogDropped(ILogger logger, long dropped, long total);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Command log {CommandLogId} of device {DeviceId} was dropped: the database rejected it.")]
    private static partial void LogRejected(ILogger logger, Exception exception, Guid commandLogId, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Storing command logs failed; they are held and tried again.")]
    private static partial void LogWriteFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Storing command logs works again.")]
    private static partial void LogWritingAgain(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} command log row(s) were not stored before the replica stopped.")]
    private static partial void LogNotStoredAtStop(ILogger logger, Exception exception, int count);
}
