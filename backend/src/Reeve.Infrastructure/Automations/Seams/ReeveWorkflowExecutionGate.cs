using Reeve.Application.Bootstrap;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Automations.Seams;

public sealed class ReeveWorkflowExecutionGate(ISafeModeState safeModeState) : IWorkflowExecutionGate
{
    public bool IsExecutionSuspended => safeModeState.IsActive;
}
