using Orleans;
using Orleans.Concurrency;

namespace Reeve.PluginHost.Grains;

[Alias("reeve.pool.ITypeScopeGrain")]
public interface ITypeScopeGrain : IGrainWithStringKey
{
    [ResponseTimeout(Envelope.EnvelopeTimeouts.ResponseCeiling)]
    [Alias("Open")]
    Task<CallResult> Open(ScopeOpen open);

    [Alias("IsOpen")]
    Task<bool> IsOpen(Guid binding);

    [ResponseTimeout(Envelope.EnvelopeTimeouts.ResponseCeiling)]
    [AlwaysInterleave, Alias("Close")]
    Task Close(Guid binding);

    [ResponseTimeout(Envelope.EnvelopeTimeouts.ResponseCeiling)]
    [Alias("Call")]
    Task<CallResult> Call(PoolCall call, CancellationToken cancellationToken = default);
}
