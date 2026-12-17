using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Protocol.Session;

public sealed class SessionPoolCaller(PoolSession session) : IPoolCaller
{
    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken) =>
        session.CallAsync(target, request, requestInfo, responseInfo, options.Deadline, MetaOf(options), cancellationToken);

    private static Dictionary<string, string>? MetaOf(PoolCallOptions options)
    {
        if (options.Lane is null && options.Binding is null)
        {
            return null;
        }

        var meta = new Dictionary<string, string>(2);
        if (options.Lane is { } lane)
        {
            meta[PoolRequestMeta.Lane] = lane;
        }

        if (options.Binding is { } binding)
        {
            meta[PoolRequestMeta.Binding] = binding.ToString("N");
        }

        return meta;
    }
}
