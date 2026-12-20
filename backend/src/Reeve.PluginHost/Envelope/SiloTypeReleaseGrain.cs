using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Concurrency;
using Orleans.Placement;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Envelope;

[SiloKeyPlacement, Reentrant, Immovable(ImmovableKind.Any)]
internal sealed class SiloTypeReleaseGrain(PoolEnvelopeRuntime runtime) : Grain, ISiloTypeReleaseGrain
{
    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    public async Task<CallResult> Release(string pluginTypeId)
    {
        try
        {
            await runtime.Scopes.ReleaseAsync(pluginTypeId, CancellationToken.None).ConfigureAwait(true);
            return new CallResult.Ok(ReadOnlyMemory<byte>.Empty);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            runtime.Logger.LogWarning("The plugin type could not be released on this silo: {ExceptionType}.", exception.GetType().Name);
            return new CallResult.Failed(new Fault(PoolCallCodes.HandlerFailed, "The plugin type could not be released on this silo.", NoData));
        }
    }
}
