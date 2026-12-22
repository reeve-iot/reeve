using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Automations.Seams;

public sealed class EveryFireIsNew : IWorkflowFireDedup
{
    public Task<bool> TryClaimFireAsync(string fireKey, TimeSpan window, CancellationToken cancellationToken) =>
        Task.FromResult(true);

    public string Fingerprint(string fireKey) => WorkflowFireKey.Fingerprint(fireKey);
}
