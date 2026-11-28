using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workflows;

namespace Reeve.Infrastructure.Cluster.OwnedUnits;

public sealed class WorkflowJournalReconcileOwnedUnit(
    WorkflowJournalReconciler reconciler,
    IOptions<WorkflowOptions> options,
    ILogger<WorkflowJournalReconcileOwnedUnit> logger) : IOwnedUnit
{
    public const string Key = "workflow-journal-reconcile";
    private CancellationTokenSource? _cts;
    private Task? _loop;

    internal static TimeSpan IntervalFor(WorkflowOptions options)
        => TimeSpan.FromSeconds(options.JournalReconcileIntervalSeconds);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_loop is not null)
        {
            return Task.CompletedTask;
        }
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cts.Token;
        _loop = Task.Run(async () =>
        {
            try { await reconciler.RunCycleAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogError(ex, "Journal reconcile startup pass failed."); }

            using var timer = new PeriodicTimer(IntervalFor(options.Value));
            do
            {
                try { await reconciler.RunCycleAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex) { logger.LogError(ex, "Journal reconcile tick failed."); }
            } while (await timer.WaitForNextTickAsync(token));
        }, token);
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
}
