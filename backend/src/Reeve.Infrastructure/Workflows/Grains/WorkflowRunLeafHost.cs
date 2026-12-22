#pragma warning disable RWMACHINE001
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunLeafHost(MachineLeafRunner runner, IServiceScopeFactory scopes) : IMachineLeafHost, IAsyncDisposable
{
    private AsyncServiceScope? segment;

    internal IServiceProvider Services => (segment ??= scopes.CreateAsyncScope()).ServiceProvider;

    public Task<MachineInput> RunAsync(MachineProgram program, RunImage image, InvokeLeaf invoke, CancellationToken cancellationToken) =>
        runner.RunAsync(program, image, invoke, Services, cancellationToken);

    public Task<MachineInput?> ResumeAsync(MachineProgram program, RunImage image, MachineDue due, CancellationToken cancellationToken) =>
        runner.ResumeAsync(program, image, due, Services, cancellationToken);

    public Task<MachineInput?> DeliverAsync(MachineProgram program, RunImage image, MachineWakeDelivery delivery, CancellationToken cancellationToken) =>
        runner.DeliverAsync(program, image, delivery, Services, cancellationToken);

    public ValueTask ReleaseAsync(CancellationToken cancellationToken) => CloseSegmentAsync();

    public ValueTask DisposeAsync() => CloseSegmentAsync();

    private ValueTask CloseSegmentAsync()
    {
        var closing = segment;
        segment = null;
        return closing?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
