using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Protocol.Session;

public readonly record struct PoolCallOptions(TimeSpan? Deadline = null, string? Lane = null, string? Owner = null, bool Urgent = false, Guid? Binding = null);

public interface IPoolCaller
{
    Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        PoolCallOptions options,
        CancellationToken cancellationToken);
}
