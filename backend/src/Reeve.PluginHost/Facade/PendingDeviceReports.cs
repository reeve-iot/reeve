using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed partial class PendingDeviceReports(HostCalls calls, TimeProvider clock, ILogger logger)
{
    public const int Limit = 2_000;

    public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan Retry = TimeSpan.FromSeconds(5);

    private readonly Lock gate = new();
    private readonly SemaphoreSlim turn = new(1, 1);
    private readonly Dictionary<(string Device, string Kind), Kept> pending = [];
    private readonly CancellationTokenSource stopping = new();
    private Task? running;
    private long reported;
    private bool overflowed;
    private bool stopped;

    public async Task ReportAsync(DeviceEventRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var kept = new Kept(request, Interlocked.Increment(ref reported), clock.GetUtcNow());
        if (JoinWaiting(kept))
        {
            return;
        }

        await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (JoinWaiting(kept))
            {
                return;
            }

            await SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsKept(request) && IsUnanswered(exception) && Keep(kept))
        {
        }
        finally
        {
            turn.Release();
        }
    }

    public async Task StopAsync(TeardownClock teardown)
    {
        Task? loop;
        lock (gate)
        {
            stopped = true;
            loop = running;
        }

        await stopping.CancelAsync().ConfigureAwait(false);
        if (loop is null)
        {
            return;
        }

        teardown.Enter("the kept device reports");
        await loop.ConfigureAwait(false);
        using var last = new CancellationTokenSource();
        Task delivery = DeliverAsync(last.Token);
        if (!await teardown.WaitAsync(delivery).ConfigureAwait(false))
        {
            await last.CancelAsync().ConfigureAwait(false);
        }

        await delivery.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (gate)
        {
            if (pending.Count > 0)
            {
                LogDropped(logger, pending.Count);
                pending.Clear();
            }
        }
    }

    private static bool IsKept(DeviceEventRequest request) => request.Kind != DeviceEventRequest.Occurred;

    private static bool IsUnanswered(Exception exception) =>
        exception is TimeoutException or HostCallFailedException { Code: PoolCallCodes.SessionEnded or InstanceFaults.SpecUnavailable };

    private bool JoinWaiting(Kept kept)
    {
        lock (gate)
        {
            if (pending.Count == 0 || stopped || !IsKept(kept.Request))
            {
                return false;
            }

            Store(kept);
            return true;
        }
    }

    private bool Keep(Kept kept)
    {
        lock (gate)
        {
            if (stopped)
            {
                return false;
            }

            if (pending.Count == 0)
            {
                LogKeeping(logger);
            }

            Store(kept);
            running ??= Task.Run(RunAsync);
            return true;
        }
    }

    private void Store(Kept kept)
    {
        var device = kept.Request.DeviceSourceId;
        if (pending.TryGetValue((device, kept.Request.Kind), out var same) && same.Order > kept.Order)
        {
            return;
        }

        if (pending.TryGetValue((device, DeviceEventRequest.Removed), out var removal) && removal.Order > kept.Order)
        {
            return;
        }

        if (kept.Request.Kind == DeviceEventRequest.Removed)
        {
            foreach (var key in pending.Where(entry => entry.Key.Device == device && entry.Value.Order < kept.Order).Select(entry => entry.Key).ToList())
            {
                pending.Remove(key);
            }
        }

        pending[(device, kept.Request.Kind)] = kept;
        if (pending.Count > Limit)
        {
            pending.Remove(pending.MinBy(entry => entry.Value.Order).Key);
            if (!overflowed)
            {
                overflowed = true;
                LogOverflowed(logger, Limit);
            }
        }
    }

    private Kept? Next()
    {
        lock (gate)
        {
            if (pending.Count == 0)
            {
                return null;
            }

            var oldest = pending.Values.MinBy(kept => kept.Order)!;
            return oldest.Request.Kind != DeviceEventRequest.Removed
                && pending.TryGetValue((oldest.Request.DeviceSourceId, DeviceEventRequest.Discovered), out var discovered)
                    ? discovered
                    : oldest;
        }
    }

    private void Settle(Kept kept)
    {
        lock (gate)
        {
            var key = (kept.Request.DeviceSourceId, kept.Request.Kind);
            if (pending.TryGetValue(key, out var current) && current.Order == kept.Order)
            {
                pending.Remove(key);
            }
        }
    }

    private async Task RunAsync()
    {
        try
        {
            await Task.Delay(FirstRetry, clock, stopping.Token).ConfigureAwait(false);
            while (!await DeliverAsync(stopping.Token).ConfigureAwait(false) || !Finished())
            {
                await Task.Delay(Retry, clock, stopping.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    private bool Finished()
    {
        lock (gate)
        {
            if (pending.Count > 0)
            {
                return false;
            }

            running = null;
            overflowed = false;
            LogDelivered(logger);
            return true;
        }
    }

    private async Task<bool> DeliverAsync(CancellationToken cancellationToken)
    {
        while (Next() is { } kept)
        {
            try
            {
                await SendAsync(kept.Delayed(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsUnanswered(exception))
            {
                return false;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                LogRefused(logger, kept.Request.Kind, kept.Request.DeviceSourceId, exception.Message);
            }

            Settle(kept);
        }

        return true;
    }

    private Task<PoolEmpty> SendAsync(DeviceEventRequest request, CancellationToken cancellationToken) =>
        calls.OrderedAsync(
            BaselineTargets.DeviceEvent,
            request,
            PoolPluginJson.Default.DeviceEventRequest,
            PoolProtocolJson.Default.PoolEmpty,
            cancellationToken,
            mayRepeat: IsKept(request));

    [LoggerMessage(Level = LogLevel.Warning, Message = "No backend replica answered a device report. The newest reports of each device are kept in memory and sent when one answers again.")]
    private static partial void LogKeeping(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "The kept device reports were sent.")]
    private static partial void LogDelivered(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "More than {Limit} device reports wait for a backend replica; the oldest ones are dropped.")]
    private static partial void LogOverflowed(ILogger logger, int limit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The backend refused the kept report '{Kind}' of the device {DeviceSourceId}: {Reason}")]
    private static partial void LogRefused(ILogger logger, string kind, string deviceSourceId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The instance stopped while no backend replica answered; {Count} kept device reports are dropped.")]
    private static partial void LogDropped(ILogger logger, int count);

    private sealed record Kept(DeviceEventRequest Request, long Order, DateTimeOffset ReportedAtUtc)
    {
        public DeviceEventRequest Delayed() =>
            Request.Kind == DeviceEventRequest.RawState ? Request with { ObservedAtUtc = ReportedAtUtc } : Request;
    }
}
