using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunStop : ILifecycleParticipant<ISiloLifecycle>, ISiloDrain, IDisposable
{
    private readonly Lock gate = new();
    private readonly CancellationTokenSource began = new();
    private readonly TimeSpan grace;
    private CancellationTokenSource stopping = new();
    private TaskCompletionSource? idle;
    private int steps;
    private bool drained;
    private CancellationTokenRegistration abort;

    public WorkflowRunStop(IOptions<WorkflowRunGrainOptions> options)
    {
        grace = options.Value.LeafStopGrace;
        Began = began.Token;
    }

    public CancellationToken Token
    {
        get
        {
            lock (gate)
            {
                return stopping.Token;
            }
        }
    }

    public CancellationToken Began { get; }

    public bool Stopping { get; private set; }

    public CancellationToken StepStarted()
    {
        lock (gate)
        {
            steps++;
            return stopping.Token;
        }
    }

    public void StepEnded()
    {
        lock (gate)
        {
            if (--steps == 0)
            {
                idle?.TrySetResult();
            }
        }
    }

    public async Task DrainAsync(CancellationToken cancellationToken)
    {
        Task ended;
        lock (gate)
        {
            drained = true;
            if (steps == 0)
            {
                return;
            }

            idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ended = idle.Task;
        }

        await ended.WaitAsync(grace, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (ended.IsCompleted)
        {
            return;
        }

        CancellationTokenSource cut;
        lock (gate)
        {
            cut = stopping;
            stopping = new();
        }

        await cut.CancelAsync().ConfigureAwait(false);
    }

    public void Participate(ISiloLifecycle lifecycle) =>
        lifecycle.Subscribe(nameof(WorkflowRunStop), ServiceLifecycleStage.Active + 1, _ => Task.CompletedTask, BeginAsync);

    public void Dispose()
    {
        abort.Dispose();
        stopping.Dispose();
        began.Dispose();
    }

    private Task BeginAsync(CancellationToken cancellationToken)
    {
        Stopping = true;
        lock (gate)
        {
            var running = stopping;
            if (!drained)
            {
                running.CancelAfter(grace);
            }

            abort = cancellationToken.Register(() => _ = running.CancelAsync());
        }

        return began.CancelAsync();
    }
}
