#pragma warning disable RWMACHINE001
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Automations.Blocks;

internal abstract record WaitCoreResult
{
    private WaitCoreResult()
    {
    }

    internal sealed record Ready(IReadOnlyDictionary<string, object?> Outputs) : WaitCoreResult;

    internal sealed record Park(SuspendResult Row, WorkflowWait Wait) : WaitCoreResult;
}
