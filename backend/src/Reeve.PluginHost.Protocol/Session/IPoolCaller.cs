using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Protocol.Session;

public enum PoolCallClass
{
    Normal,
    Urgent,
    Reserved,
}

public readonly record struct PoolCallOptions(TimeSpan? Deadline = null, string? Lane = null, string? Owner = null, PoolCallClass Class = PoolCallClass.Normal, Guid? Binding = null, string? Work = null);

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
