using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Automations.Seams;

public sealed class ReeveWorkflowFireDedup(WindowClaim windows, HolderWindowClaim holderWindows) : IWorkflowFireDedup
{
    public const string Use = "fire";

    public Task<bool> TryClaimFireAsync(string fireKey, TimeSpan window, CancellationToken cancellationToken) =>
        FireDedupKey.IsPayloadNamed(fireKey)
            ? holderWindows.TryClaimAsync(Use, fireKey, window, cancellationToken)
            : windows.TryClaimAsync(Use, fireKey, window, Use, cancellationToken);

    public string Fingerprint(string fireKey) => WorkflowFireKey.Fingerprint(fireKey);
}
