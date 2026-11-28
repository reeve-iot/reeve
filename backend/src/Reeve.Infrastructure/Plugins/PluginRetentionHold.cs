using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginRetentionHold : IAsyncDisposable
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    internal static readonly TimeSpan DetachedReclaimDeadline = TimeSpan.FromMinutes(10);

    private IClusterMutex? _install;
    private IClusterMutex? _start;

    private PluginRetentionHold()
    {
    }

    internal static TimeSpan BudgetOf(PluginsOptions options) =>
        TimeSpan.FromSeconds(Math.Max(0, options.RetentionLockWaitSeconds));

    internal static async Task<(PluginRetentionHold? Hold, string? BlockedOn)> TakeAsync(
        IClusterMutexProvider locks,
        Guid repositoryId,
        string pluginTypeId,
        TimeSpan budget,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var hold = new PluginRetentionHold();
        var elapsed = Stopwatch.StartNew();
        try
        {
            hold._install = await AcquireAsync(
                locks, PluginRepositoryService.InstallLockKey(repositoryId, pluginTypeId), elapsed, budget, logger, cancellationToken)
                .ConfigureAwait(false);
            if (hold._install is null)
            {
                return (null, "an install");
            }

            hold._start = await AcquireAsync(
                locks, PluginRepositoryService.UpdateStartLockKey(pluginTypeId), elapsed, budget, logger, cancellationToken)
                .ConfigureAwait(false);
            if (hold._start is null)
            {
                await hold.DisposeAsync().ConfigureAwait(false);
                return (null, "an update start or an instance delete");
            }

            return (hold, null);
        }
        catch
        {
            await hold.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task<IClusterMutex?> AcquireAsync(
        IClusterMutexProvider locks, string key, Stopwatch elapsed, TimeSpan budget, ILogger logger, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                if (await locks.TryAcquireAsync(key, cancellationToken).ConfigureAwait(false) is { } handle)
                {
                    return handle;
                }
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or ObjectDisposedException))
            {
                logger.LogWarning(ex, "Plugin retention: acquiring {LockKey} faulted; retrying inside the budget.", key);
            }

            if (elapsed.Elapsed >= budget)
            {
                return null;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    internal bool IsLost => _install?.Lost.IsCancellationRequested == true || _start?.Lost.IsCancellationRequested == true;

    public async ValueTask DisposeAsync()
    {
        var start = Interlocked.Exchange(ref _start, null);
        if (start is not null)
        {
            await start.DisposeAsync().ConfigureAwait(false);
        }

        var install = Interlocked.Exchange(ref _install, null);
        if (install is not null)
        {
            await install.DisposeAsync().ConfigureAwait(false);
        }
    }
}
