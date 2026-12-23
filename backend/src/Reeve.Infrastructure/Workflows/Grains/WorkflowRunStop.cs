using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Runtime;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunStop : ILifecycleParticipant<ISiloLifecycle>, IDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private readonly CancellationTokenSource began = new();
    private readonly TimeSpan grace;
    private CancellationTokenRegistration abort;

    public WorkflowRunStop(IOptions<WorkflowRunGrainOptions> options)
    {
        grace = options.Value.LeafStopGrace;
        Token = stopping.Token;
        Began = began.Token;
    }

    public CancellationToken Token { get; }

    public CancellationToken Began { get; }

    public bool Stopping { get; private set; }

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
        stopping.CancelAfter(grace);
        abort = cancellationToken.Register(() => _ = stopping.CancelAsync());
        return began.CancelAsync();
    }
}
