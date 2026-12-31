using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal interface IPooledFunnel
{
    Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        string owner,
        PoolCallClass callClass,
        CancellationToken cancellationToken);

    Task<TResponse> CallThisIncarnationAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        string owner,
        PoolCallClass callClass,
        CancellationToken cancellationToken);
}
