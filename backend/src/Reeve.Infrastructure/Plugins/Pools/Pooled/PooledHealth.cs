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
            current = Bounded(report);
        }
    }

    public void Offer(PluginHealthReport report)
    {
        lock (gate)
        {
            if (report.CheckedAtUtc >= current.CheckedAtUtc)
            {
                current = Bounded(report);
            }
        }
    }

    public PluginHealthReport Read()
    {
        PluginHealthReport report;
        TaskCompletionSource? refresh = null;
        lock (gate)
        {
            report = current;
            if (!refreshing)
            {
                refreshing = true;
                refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                settled = refresh.Task;
            }
        }

        if (refresh is not null)
        {
            _ = Task.Run(() => RefreshAsync(refresh));
        }

        return report;
    }

    private async Task RefreshAsync(TaskCompletionSource refresh)
    {
        PluginHealthReport report;
        try
        {
            report = Bounded(await read().ConfigureAwait(false));
        }
        catch (PoolCallException exception)
        {
            report = Failed(exception);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            report = Unhealthy($"The plugin's health could not be read: {exception.Message}");
        }

        lock (gate)
        {
            current = report;
            refreshing = false;
        }

        refresh.SetResult();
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
