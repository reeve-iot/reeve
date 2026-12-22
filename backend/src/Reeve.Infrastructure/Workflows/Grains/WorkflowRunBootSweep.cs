#pragma warning disable RWMACHINE001
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowRunBootSweep(IMachineRunStore store, IGrainFactory grains, ILogger<WorkflowRunBootSweep> logger)
    : ILifecycleParticipant<ISiloLifecycle>, IDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private Task sweep = Task.CompletedTask;

    public void Participate(ISiloLifecycle lifecycle) =>
        lifecycle.Subscribe(nameof(WorkflowRunBootSweep), ServiceLifecycleStage.Active + 1, StartAsync, StopAsync);

    public void Dispose() => stopping.Dispose();

    private Task StartAsync(CancellationToken cancellationToken)
    {
        var token = stopping.Token;
        sweep = Task.Run(() => SweepAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task StopAsync(CancellationToken cancellationToken)
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        await sweep.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task SweepAsync(CancellationToken cancellationToken)
    {
        try
        {
            var rows = await store.ListUnfinishedAsync(null, cancellationToken).ConfigureAwait(false);
            foreach (var row in rows.Where(row => row.State is MachineRunState.Running or MachineRunState.Parked))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await DriveAsync(row.ExecutionId).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            LogSweepFailed(logger, exception);
        }
    }

    private async Task DriveAsync(Guid executionId)
    {
        try
        {
            await grains.GetGrain<IWorkflowRunGrain>(executionId).Run().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogRunNotDriven(logger, exception, executionId);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The unfinished workflow runs could not be listed when the silo started; their own reminders drive the ones that have them.")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The workflow run {ExecutionId} could not be driven when the silo started.")]
    private static partial void LogRunNotDriven(ILogger logger, Exception exception, Guid executionId);
}
