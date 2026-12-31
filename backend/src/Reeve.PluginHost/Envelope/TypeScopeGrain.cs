using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Concurrency;
using Orleans.Placement;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Envelope;

[Reentrant]
[Immovable(ImmovableKind.Rebalancer)]
internal sealed class TypeScopeGrain(PoolEnvelopeRuntime runtime) : Grain, ITypeScopeGrain
{
    private ScopeOpen? opened;
    private CancellationTokenRegistration homeLoss;
    private CancellationTokenSource? homeEnd;

    public async Task<CallResult> Open(ScopeOpen open)
    {
        if (opened is not null)
        {
            return new CallResult.Failed(new Fault(PluginCallCodes.InstanceExists, "This scope is already open.", new Dictionary<string, string>()));
        }

        opened = open;
        var result = await runtime.OpenScopeAsync(open.Opening, open.Describe, CancellationToken.None).ConfigureAwait(true);
        if (!ReferenceEquals(opened, open))
        {
            if (result is CallResult.Ok)
            {
                await runtime.Scopes.CloseAsync(open.Binding, CancellationToken.None).ConfigureAwait(true);
            }

            return new CallResult.NotRunning();
        }

        if (result is CallResult.Ok)
        {
            runtime.Homes.Remember(open.Binding, open.HomeReplicaId, open.HomeIncarnation);
            CloseWhenItEnds(open);
            DelayDeactivation(TimeSpan.MaxValue);
            return result;
        }

        opened = null;
        return result;
    }

    public async Task Close(Guid binding)
    {
        if (opened?.Binding != binding)
        {
            return;
        }

        await ForgetAsync().ConfigureAwait(true);
        DeactivateOnIdle();
    }

    public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken) =>
        await ForgetAsync().ConfigureAwait(true);

    public Task<bool> IsOpen(Guid binding) => Task.FromResult(opened?.Binding == binding);

    public Task<CallResult> Call(PoolCall call, CancellationToken cancellationToken = default)
    {
        if (opened is not { } scope || call.Binding != scope.Binding)
        {
            return Task.FromResult<CallResult>(new CallResult.NotRunning());
        }

        var (pluginTypeId, _) = ScopeKeys.Parse(this.GetPrimaryKeyString());
        return runtime.CallScopeAsync(pluginTypeId, scope.Subject, call, cancellationToken);
    }

    private void CloseWhenItEnds(ScopeOpen open)
    {
        var self = GrainFactory.GetGrain<ITypeScopeGrain>(this.GetPrimaryKeyString());
        homeEnd = CancellationTokenSource.CreateLinkedTokenSource(runtime.Homes.LostOf(open.HomeReplicaId, open.HomeIncarnation), runtime.Homes.RefusedOf(open.Binding), runtime.Scopes.EndedOf(open.Binding));
        homeLoss = homeEnd.Token.UnsafeRegister(state => _ = CloseEndedAsync(self, open.Binding), null);
    }

    private async Task CloseEndedAsync(ITypeScopeGrain self, Guid binding)
    {
        try
        {
            await self.Close(binding).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            runtime.Logger.LogWarning("A scope that ended or lost its home could not be closed: {ExceptionType}.", exception.GetType().Name);
        }
    }

    private async Task ForgetAsync()
    {
        if (opened is not { } previous)
        {
            return;
        }

        opened = null;
        await homeLoss.DisposeAsync().ConfigureAwait(true);
        homeEnd?.Dispose();
        homeEnd = null;
        runtime.Homes.Forget(previous.Binding);
        await runtime.Scopes.CloseAsync(previous.Binding, CancellationToken.None).ConfigureAwait(true);
    }
}
