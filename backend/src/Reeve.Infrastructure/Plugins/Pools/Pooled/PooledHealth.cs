using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledHealth(Func<Task<PluginHealthReport>> read, Func<string> poolNotRunning, TimeProvider timeProvider)
{
    private readonly object gate = new();
    private PluginHealthReport current = new(PluginHealthStatus.Unknown, null, timeProvider.GetUtcNow());
    private Task settled = Task.CompletedTask;
    private DateTimeOffset reportedAt = DateTimeOffset.MinValue;
    private long placed;
    private bool refreshing;

    public PluginHealthReport Current
    {
        get
        {
            lock (gate)
            {
                return current;
            }
        }
    }

    public Task Settled
    {
        get
        {
            lock (gate)
            {
                return settled;
            }
        }
    }

    public void Prime(PluginHealthReport report)
    {
        lock (gate)
        {
            Place(report);
        }
    }

    public void Offer(PluginHealthReport report)
    {
        lock (gate)
        {
            if (report.CheckedAtUtc >= reportedAt)
            {
                Place(report);
            }
        }
    }

    public PluginHealthReport Read()
    {
        PluginHealthReport report;
        TaskCompletionSource? refresh = null;
        long since = 0;
        lock (gate)
        {
            report = current;
            if (!refreshing)
            {
                refreshing = true;
                refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                settled = refresh.Task;
                since = placed;
            }
        }

        if (refresh is not null)
        {
            _ = Task.Run(() => RefreshAsync(refresh, since));
        }

        return report;
    }

    private async Task RefreshAsync(TaskCompletionSource refresh, long since)
    {
        Refreshed refreshed;
        try
        {
            refreshed = new Refreshed.Answered(await read().ConfigureAwait(false));
        }
        catch (PoolCallException exception)
        {
            refreshed = new Refreshed.Failed(Failed(exception));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            refreshed = new Refreshed.Failed(Unhealthy($"The plugin's health could not be read: {exception.Message}"));
        }

        lock (gate)
        {
            if (placed == since)
            {
                Keep(refreshed);
            }

            refreshing = false;
        }

        refresh.SetResult();
    }

    private void Keep(Refreshed refreshed)
    {
        switch (refreshed)
        {
            case Refreshed.Answered answered:
                Place(answered.Report);
                break;
            case Refreshed.Failed failed:
                current = failed.Report;
                break;
            default:
                throw new InvalidOperationException($"The refresh outcome {refreshed.GetType().Name} is not a known case.");
        }
    }

    private void Place(PluginHealthReport report)
    {
        current = Bounded(report);
        reportedAt = report.CheckedAtUtc;
        placed++;
    }

    private abstract record Refreshed
    {
        public sealed record Answered(PluginHealthReport Report) : Refreshed;

        public sealed record Failed(PluginHealthReport Report) : Refreshed;
    }

    private static PluginHealthReport Bounded(PluginHealthReport report) =>
        report with { Message = PoolCallLimits.CutMessage(report.Message) };

    private PluginHealthReport Failed(PoolCallException exception) => exception.Code switch
    {
        PoolCallCodes.DeadlineExceeded => Unhealthy($"The plugin's health getter did not answer within {PoolDeadlines.Health.TotalSeconds:0} s."),
        PluginCallCodes.PluginFailed or PluginCallCodes.PluginArgumentInvalid or PluginCallCodes.PluginForwardedAgain => Unhealthy($"The plugin's health getter threw {exception.Message}"),
        PoolCallCodes.SessionEnded => new PluginHealthReport(PluginHealthStatus.Faulted, poolNotRunning(), timeProvider.GetUtcNow()),
        _ => Unhealthy($"The plugin's health could not be read: {exception.Message}"),
    };

    private PluginHealthReport Unhealthy(string message) =>
        new(PluginHealthStatus.Unhealthy, message, timeProvider.GetUtcNow());
}
