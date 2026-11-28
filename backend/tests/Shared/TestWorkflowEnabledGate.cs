using Reeve.Infrastructure.Automations;

namespace Reeve.Tests.Shared;

internal static class TestWorkflowEnabledGate
{
    public static IWorkflowEnabledGate AllEnabled { get; } = new Always();

    private sealed class Always : IWorkflowEnabledGate
    {
        public Task<bool> IsEnabledAsync(Guid workflowId, CancellationToken cancellationToken) => Task.FromResult(true);
    }
}
