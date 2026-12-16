using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Plugins.Pools.External;

internal sealed partial class PoolHostKeys(
    IPoolPublications publications,
    PoolHostUnit unit,
    Lazy<IKeyedResources> keyed,
    TimeProvider timeProvider,
    ILogger<PoolHostKeys> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private readonly Channel<byte> published = Channel.CreateBounded<byte>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    private readonly HashSet<string> failing = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var observation = publications.Observe(_ => published.Writer.TryWrite(0));
        using var timer = new PeriodicTimer(Interval, timeProvider);
        Task<bool>? tick = null;
        Task<bool>? wake = null;
        try
        {
            await ReconcileAsync(stoppingToken).ConfigureAwait(false);
            while (true)
            {
                tick ??= timer.WaitForNextTickAsync(stoppingToken).AsTask();
                wake ??= published.Reader.WaitToReadAsync(stoppingToken).AsTask();
                var done = await Task.WhenAny(tick, wake).ConfigureAwait(false);
                if (!await done.ConfigureAwait(false))
                {
                    return;
                }

                if (ReferenceEquals(done, tick))
                {
                    tick = null;
                }
                else
                {
                    wake = null;
                    published.Reader.TryRead(out _);
                }

                await ReconcileAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        var hosted = publications.Published.Select(replica => replica.PoolId).ToHashSet(StringComparer.Ordinal);
        foreach (var tenure in unit.Tenures)
        {
            if (!hosted.Contains(tenure.Key))
            {
                await EndAsync(tenure, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var poolId in hosted)
        {
            if (!unit.Holds(poolId))
            {
                await CreateAsync(poolId, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task CreateAsync(string poolId, CancellationToken cancellationToken)
    {
        CreateOutcome outcome;
        try
        {
            outcome = await keyed.Value.CreateAsync(PoolHostUnit.Kind, poolId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (failing.Add(poolId))
            {
                LogCreateFailed(logger, exception, poolId);
            }

            return;
        }

        if (failing.Remove(poolId))
        {
            LogCreateRecovered(logger, poolId);
        }

        switch (outcome)
        {
            case CreateOutcome.Created:
                LogCreated(logger, poolId);
                break;
            case CreateOutcome.NotEligible:
                LogNotEligible(logger, poolId);
                break;
            default:
                LogCreateDeferred(logger, poolId, outcome);
                break;
        }
    }

    private async Task EndAsync(OwnedContext tenure, CancellationToken cancellationToken)
    {
        try
        {
            await tenure.EndAsync(cancellationToken).ConfigureAwait(false);
            LogEnded(logger, tenure.Key);
        }
        catch (OwnershipLostException)
        {
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            LogEndFailed(logger, exception, tenure.Key);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId}: its host key is created on this replica.")]
    private static partial void LogCreated(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Pool {PoolId}: the host key was not created now ({Outcome}); the next pass asks again.")]
    private static partial void LogCreateDeferred(ILogger logger, string poolId, CreateOutcome outcome);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pool {PoolId}: this replica may not own the pool's host key, so requests for the pool cannot find it here.")]
    private static partial void LogNotEligible(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId}: the host key could not be created; every pass asks again.")]
    private static partial void LogCreateFailed(ILogger logger, Exception exception, string poolId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId}: the database answers the host key's creation again.")]
    private static partial void LogCreateRecovered(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId}: the pool's session ended here, so its host key is ended.")]
    private static partial void LogEnded(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId}: the host key could not be ended; the library ends it as a release.")]
    private static partial void LogEndFailed(ILogger logger, Exception exception, string poolId);
}
