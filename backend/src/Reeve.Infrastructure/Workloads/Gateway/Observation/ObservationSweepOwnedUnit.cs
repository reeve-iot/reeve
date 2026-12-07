using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed partial class ObservationSweepOwnedUnit(
    ObservationSweeper sweeper,
    IOptions<WorkloadObservationReplicationOptions> options,
    TimeProvider time,
    ILogger<ObservationSweepOwnedUnit> logger) : IOwnedUnit
{
    public const string Key = "workload-observation-sweep";

    private readonly TimeSpan _interval = TimeSpan.FromSeconds(options.Value.InstanceRegistrationSeconds);
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private long _passes;

    internal long Passes => Interlocked.Read(ref _passes);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_loop is not null) return Task.CompletedTask;

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cts.Token;
        _loop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(_interval, time);
            do
            {
                try
                {
                    await sweeper.SweepAsync(token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Observation sweep tick failed.");
                }

                Interlocked.Increment(ref _passes);
            } while (await timer.WaitForNextTickAsync(token));
        }, token);

        LogObservationSweepStarted(logger, _interval);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts is null) return;

        await _cts.CancelAsync();
        if (_loop is not null)
        {
            try { await _loop; } catch (OperationCanceledException) { }
        }

        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Observation sweep started (interval {Interval}).")]
    private static partial void LogObservationSweepStarted(ILogger logger, TimeSpan interval);
}
