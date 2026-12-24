using Reeve.Infrastructure.Locks;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Automations.Seams;

public sealed class ClusterWorkflowLeaderGate(ISessionLocks locks) : IWorkflowLeaderGate
{
    public async Task RunUnderLeaderAsync(string key, Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        await using var held = await locks.TryAcquireAsync(key, cancellationToken).ConfigureAwait(false);
        if (held is not null)
            await work(cancellationToken).ConfigureAwait(false);
    }
}
