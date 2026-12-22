using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Workloads.Gateway.Outage;

namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public sealed partial class WorkloadPresenceSweepOwnedUnit(
    WorkloadPresenceSweeper sweeper,
    ISessionOutagePass sessionOutage,
    IOptions<WorkloadGatewayOptions> options,
    ILogger<WorkloadPresenceSweepOwnedUnit> logger,
    TimeProvider? timeProvider = null) : IOwnedUnit
{
    public const string Key = "workload-presence-sweep";

    private readonly TimeSpan _interval = options.Value.PresenceSweepInterval;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_loop is not null)
        {
            return Task.CompletedTask;
        }

        sessionOutage.Reset();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cts.Token;
        _loop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(_interval, _time);
            do
            {
                if (!await RunGuardedAsync(sweeper.SweepAsync, "Workload presence sweep", token)
                    || !await RunGuardedAsync(sessionOutage.RunAsync, "Session outage pass", token))
                {
                    break;
                }
            } while (await timer.WaitForNextTickAsync(token));
        }, token);

        LogPresenceSweepStarted(logger, _interval);
        return Task.CompletedTask;
    }

    private async Task<bool> RunGuardedAsync(Func<CancellationToken, Task> step, string name, CancellationToken token)
    {
        try
        {
            await step(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Step} tick failed.", name);
        }

        return true;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts is null)
        {
            return;
        }

        await _cts.CancelAsync();
        if (_loop is not null)
        {
            try { await _loop; } catch (OperationCanceledException) { }
        }

        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Workload presence sweep started (interval {Interval}).")]
    private static partial void LogPresenceSweepStarted(ILogger logger, TimeSpan interval);
}
