using Orleans;
using Orleans.Concurrency;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;

namespace Reeve.PluginHost.Envelope;

[Reentrant]
internal sealed class TypeScopeGrain(PoolEnvelopeRuntime runtime) : Grain, ITypeScopeGrain
{
    private ScopeOpen? opened;

    public Task Open(ScopeOpen open)
    {
        Forget();
        opened = open;
        runtime.Homes.Remember(open.Binding, open.HomeReplicaId);
        return Task.CompletedTask;
    }

    public Task Close()
    {
        Forget();
        return Task.CompletedTask;
    }

    public override Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        Forget();
        return Task.CompletedTask;
    }

    public Task<CallResult> Call(PoolCall call, CancellationToken cancellationToken = default)
    {
        if (opened is not { } scope || call.Binding != scope.Binding)
        {
            return Task.FromResult<CallResult>(new CallResult.NotRunning());
        }

        var (pluginTypeId, subjectId) = ScopeKeys.Parse(this.GetPrimaryKeyString());
        return runtime.CallScopeAsync(pluginTypeId, subjectId, call, cancellationToken);
    }

    private void Forget()
    {
        if (opened is { } previous)
        {
            runtime.Homes.Forget(previous.Binding);
            opened = null;
        }
    }
}
