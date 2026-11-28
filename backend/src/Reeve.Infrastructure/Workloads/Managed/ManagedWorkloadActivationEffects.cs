using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Workloads.Consent;

namespace Reeve.Infrastructure.Workloads.Managed;

public sealed record ManagedWorkloadEffectsWait(TimeSpan Bound, TimeSpan Poll)
{
    public static ManagedWorkloadEffectsWait Default { get; } = new(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(250));
}

public sealed class ManagedWorkloadActivationEffects(IServiceScopeFactory scopes, TimeProvider time, ManagedWorkloadEffectsWait wait)
{
    public async Task RunAsync(string feature, Func<bool> servesActivated, CancellationToken cancellationToken)
    {
        using var bound = new CancellationTokenSource(wait.Bound, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(bound.Token, cancellationToken);
        while (!servesActivated())
        {
            try
            {
                await Task.Delay(wait.Poll, time, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (bound.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new AppliedSnapshotEffectsException(
                    $"This replica does not serve the activated version of '{feature}' yet, so the consent of the workloads is not enforced against it; the effects are repeated.");
            }
        }

        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWorkloadConsentEnforcer>().EnforceAllAsync(cancellationToken).ConfigureAwait(false);
    }
}
