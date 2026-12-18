using Orleans;
using Orleans.Concurrency;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;

namespace Reeve.PluginHost.Envelope;

[Reentrant]
internal sealed class TypeScopeGrain(PoolEnvelopeRuntime runtime) : Grain, ITypeScopeGrain
{
    private ScopeOpen? opened;

    public async Task<CallResult> Open(ScopeOpen open)
    {
        await ForgetAsync().ConfigureAwait(true);
        var result = await runtime.OpenScopeAsync(open.Opening, CancellationToken.None).ConfigureAwait(true);
        if (result is CallResult.Ok)
        {
            opened = open;
            runtime.Homes.Remember(open.Binding, open.HomeReplicaId);
        }

        return result;
    }

    public async Task Close() => await ForgetAsync().ConfigureAwait(true);

    public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken) =>
        await ForgetAsync().ConfigureAwait(true);

    public Task<CallResult> Call(PoolCall call, CancellationToken cancellationToken = default)
    {
        if (opened is not { } scope || call.Binding != scope.Binding)
        {
            return Task.FromResult<CallResult>(new CallResult.NotRunning());
        }

        var (pluginTypeId, subjectId) = ScopeKeys.Parse(this.GetPrimaryKeyString());
        return runtime.CallScopeAsync(pluginTypeId, subjectId, call, cancellationToken);
    }

    private async Task ForgetAsync()
    {
        if (opened is not { } previous)
        {
            return;
        }

        opened = null;
        runtime.Homes.Forget(previous.Binding);
        await runtime.Scopes.CloseAsync(previous.Binding, CancellationToken.None).ConfigureAwait(true);
    }
}
