using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Helpers;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Helpers;

public sealed partial class HelperTimeTickOwnedUnit : IOwnedUnit
{
    public const string Key = "helper-time-tick";

    private readonly HelperGraphView _view;
    private readonly IConfigActionRunner _runner;
    private readonly IHelperEvaluationQueue _queue;
    private readonly ISystemClock _clock;
    private readonly TimeSpan _interval;
    private readonly ILogger<HelperTimeTickOwnedUnit> _logger;

    private CancellationTokenSource? _cts;
    private Task? _loop;

    public HelperTimeTickOwnedUnit(
        HelperGraphView view,
        IConfigActionRunner runner,
        IHelperEvaluationQueue queue,
        ISystemClock clock,
        IOptions<HelpersOptions> options,
        ILogger<HelperTimeTickOwnedUnit> logger)
    {
        _view = view;
        _runner = runner;
        _queue = queue;
        _clock = clock;
        _interval = options.Value.TimeTickInterval;
        _logger = logger;
    }

    internal Task RunTickAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.CompletedTask;

        return _runner.TryRunAsync(_ =>
        {
            if (_view.TryGet() is not { } graph)
                return Task.CompletedTask;
            var dependents = graph.ClockDependents;
            if (dependents.Count == 0)
                return Task.CompletedTask;
            var now = _clock.UtcNow;
            foreach (var helperId in dependents)
                _queue.Enqueue(new HelperEvaluationRequest(helperId, HelperTriggerSource.Time, now));
            LogTickEnqueued(_logger, dependents.Count);
            return Task.CompletedTask;
        }, cancellationToken);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_loop is not null)
            return Task.CompletedTask;

        if (_interval <= TimeSpan.Zero)
        {
            _logger.LogInformation(
                "HelperTimeTickOwnedUnit is disabled (Helpers:TimeTickIntervalSeconds <= 0); helpers "
                + "reading ${{now.*}} will only re-evaluate when another dependency reports.");
            return Task.CompletedTask;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cts.Token;
        LogUnitStarted(_logger, _interval.TotalSeconds);

        _loop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(_interval);
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                try
                {
                    await RunTickAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Helper time tick failed.");
                }
            }
        }, token);

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts is null)
            return;

        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            if (_loop is not null)
                await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            _loop = null;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Helper time tick enqueued {Count} clock-dependent helper(s).")]
    private static partial void LogTickEnqueued(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "HelperTimeTickOwnedUnit started; clock-dependent helpers re-evaluate every {IntervalSeconds:F0}s.")]
    private static partial void LogUnitStarted(ILogger logger, double intervalSeconds);
}
