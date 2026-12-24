using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunLeafHost(MachineLeafRunner runner, IServiceScopeFactory scopes, WorkflowRunScripting scripting, WorkflowRunExecutionCount execution,
    InterruptedRunHold hold, WorkflowRunHttpCalls httpCalls)
    : IMachineLeafHost, IAsyncDisposable
{
    private AsyncServiceScope? segment;
    private IReadOnlyList<WorkflowRunPinnedVersion>? pinned;

    internal IServiceProvider Services => (segment ??= scopes.CreateAsyncScope()).ServiceProvider;

    public async Task<MachineInput> RunAsync(MachineProgram program, RunImage image, InvokeLeaf invoke, CancellationToken cancellationToken)
    {
        await hold.WaitAsync(image.Clock.StartedAt, cancellationToken).ConfigureAwait(false);
        execution.Executing();
        var recorder = Services.GetRequiredService<IWorkflowHttpCallRecorder>();
        try
        {
            return await runner.RunAsync(program, image, invoke, Services, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            httpCalls.Add(recorder.Drain(), image.Frames.OfType<RunImageLoopFrame>().LastOrDefault()?.Index);
        }
    }

    public Task<MachineInput?> ResumeAsync(MachineProgram program, RunImage image, MachineDue due, CancellationToken cancellationToken) =>
        ReleasingUnansweredAsync(async () =>
        {
            await RefuseWakeAsync(image, cancellationToken).ConfigureAwait(false);
            return await runner.ResumeAsync(program, image, due, Services, cancellationToken).ConfigureAwait(false);
        });

    public Task<MachineInput?> DeliverAsync(MachineProgram program, RunImage image, MachineWakeDelivery delivery, CancellationToken cancellationToken) =>
        ReleasingUnansweredAsync(async () =>
        {
            await RefuseWakeAsync(image, cancellationToken).ConfigureAwait(false);
            return await runner.DeliverAsync(program, image, delivery, Services, cancellationToken).ConfigureAwait(false);
        });

    public Task BeforeSleepEndsAsync(MachineProgram program, RunImage image, CancellationToken cancellationToken) =>
        RefuseWakeAsync(image, cancellationToken);

    public ValueTask ReleaseAsync(CancellationToken cancellationToken) => CloseSegmentAsync();

    public ValueTask DisposeAsync() => CloseSegmentAsync();

    private async Task RefuseWakeAsync(RunImage image, CancellationToken cancellationToken)
    {
        pinned ??= await scripting.PinnedAsync(image, cancellationToken).ConfigureAwait(false);
        await scripting.RefuseWakeAsync(pinned, image.ExecutionId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<MachineInput?> ReleasingUnansweredAsync(Func<Task<MachineInput?>> wake)
    {
        MachineInput? answer = null;
        try
        {
            answer = await wake().ConfigureAwait(false);
            return answer;
        }
        finally
        {
            if (answer is null)
            {
                await CloseSegmentAsync().ConfigureAwait(false);
            }
        }
    }

    private ValueTask CloseSegmentAsync()
    {
        var closing = segment;
        segment = null;
        return closing?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
