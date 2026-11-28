using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Plugins.Workloads;

public sealed class WorkloadOrphanSweepOwnedUnit(
    IServiceScopeFactory scopeFactory,
    IOptions<WorkloadOrphanSweepOptions> options,
    ILogger<WorkloadOrphanSweepOwnedUnit> logger) : IOwnedUnit
{
    public const string Key = "workload-orphan-sweep";

    private CancellationTokenSource? cts;
    private Task? loop;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (loop is not null)
        {
            return Task.CompletedTask;
        }

        cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = cts.Token;

        loop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(options.Value.Interval);

            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                try
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<WorkloadOrphanSweep>()
                        .SweepAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Orphaned-workload sweep tick failed; retrying on the next tick.");
                }
            }
        }, token);

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (cts is null)
        {
            return;
        }

        await cts.CancelAsync().ConfigureAwait(false);
        if (loop is not null)
        {
            try { await loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }

        cts.Dispose();
        cts = null;
        loop = null;
    }
}
