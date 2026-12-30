using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Protocol.Session;

public enum PoolCallClass
{
    Normal,
    Urgent,
    WorkloadFrame,
}

public abstract record PoolRoute
{
    private PoolRoute()
    {
    }

    public sealed record Instance(Guid InstanceId, bool MayRepeat = false, long? Incarnation = null) : PoolRoute;

    public sealed record Binding(Guid BindingId, string? HomeHint = null) : PoolRoute;

    public sealed record Replica(string ReplicaId) : PoolRoute;
}

public readonly record struct PoolCallOptions(TimeSpan? Deadline = null, string? Lane = null, string? Owner = null, PoolCallClass Class = PoolCallClass.Normal, PoolRoute? Route = null, string? Work = null, bool DeadlineFromSend = false)
{
    public Guid? Binding => Route is PoolRoute.Binding binding ? binding.BindingId : null;
}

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
