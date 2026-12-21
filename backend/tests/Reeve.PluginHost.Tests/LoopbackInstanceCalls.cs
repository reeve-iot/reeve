using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Protocol.Tests;

namespace Reeve.PluginHost.Tests;

internal sealed class LoopbackInstanceCalls(LoopbackPair pair) : IInstanceCalls
{
    public Task<TResponse> CallAsync<TRequest, TResponse>(
        Guid instanceId,
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan? deadline,
        CancellationToken cancellationToken) =>
        pair.A.CallAsync(target, request, requestInfo, responseInfo, deadline, null, cancellationToken);
}
