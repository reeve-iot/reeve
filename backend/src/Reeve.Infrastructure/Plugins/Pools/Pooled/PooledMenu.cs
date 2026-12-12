using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record RemoteMenu(bool HasContract, TimeSpan MinInterval);

internal sealed partial class PooledMenu(
    Func<CancellationToken, Task<InstanceMenu>> read, ILogger logger, Guid instanceId, RemoteMenu? remote, TimeProvider time)
{
    private static readonly InstanceMenu Empty = new(null, null, null, []);

    private readonly object gate = new();
    private InstanceMenu current = Empty;
    private Task settled = Task.CompletedTask;
    private bool hasContract = remote?.HasContract ?? false;
    private DateTimeOffset? lastStartedAt;
    private bool refreshing;
    private int generation;

    public InstanceMenu Current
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

    public void Prime(InstanceMenu menu)
    {
        lock (gate)
        {
            current = menu;
            hasContract = menu.Views is not null || menu.Navigation is not null || menu.Actions is not null || menu.Failures.Count > 0;
            generation++;
        }
    }

    public InstanceMenu Read()
    {
        InstanceMenu menu;
        TaskCompletionSource? refresh = null;
        int started = 0;
        lock (gate)
        {
            menu = current;
            if (hasContract && !refreshing && IsDue())
            {
                refreshing = true;
                lastStartedAt = time.GetUtcNow();
                started = generation;
                refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                settled = refresh.Task;
            }
        }

        if (refresh is not null)
        {
            _ = Task.Run(() => RefreshAsync(refresh, started));
        }

        return menu;
    }

    private bool IsDue() => remote is null || lastStartedAt is not { } started || time.GetUtcNow() - started >= remote.MinInterval;

    private async Task RefreshAsync(TaskCompletionSource refresh, int startedGeneration)
    {
        InstanceMenu? fresh = null;
        try
        {
            fresh = await read(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            fresh = null;
        }

        lock (gate)
        {
            if (fresh is not null && generation == startedGeneration)
            {
                current = fresh;
            }

            refreshing = false;
        }

        if (fresh is not null)
        {
            foreach (var failure in fresh.Failures)
            {
                LogMenuMemberFailed(logger, instanceId, PoolCallLimits.CutMessage(failure.Member), PoolCallLimits.CutMessage(failure.ExceptionType));
            }
        }

        refresh.SetResult();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The {Member} getter of the plugin instance {InstanceId:N} threw {ExceptionType}.")]
    private static partial void LogMenuMemberFailed(ILogger logger, Guid instanceId, string? member, string? exceptionType);
}
