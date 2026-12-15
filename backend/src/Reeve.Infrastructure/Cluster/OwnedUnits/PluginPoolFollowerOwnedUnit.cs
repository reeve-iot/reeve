using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Applications;

namespace Reeve.Infrastructure.Cluster.OwnedUnits;

public sealed partial class PluginPoolFollowerOwnedUnit(
    PluginPoolFollower follower,
    TimeProvider timeProvider,
    ILogger<PluginPoolFollowerOwnedUnit> logger) : IOwnedUnit
{
    public const string Key = "plugin-pool-follower";

    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private CancellationTokenSource? _cts;
    private Task? _loop;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_loop is not null)
        {
            return Task.CompletedTask;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cts.Token;
        _loop = Task.Run(() => RunAsync(token), token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts is null)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    private async Task RunAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(Interval, timeProvider);
        do
        {
            try
            {
                await follower.FollowAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                LogFailed(logger, exception);
            }
        }
        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bringing the plugin pools to this build failed; it is tried again in a minute.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
