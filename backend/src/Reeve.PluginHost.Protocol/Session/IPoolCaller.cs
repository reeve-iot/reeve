using System.Text.Json.Serialization.Metadata;

namespace Reeve.PluginHost.Protocol.Session;

public enum PoolCallClass
{
    Normal,
    Urgent,
    Reserved,
}

public abstract record PoolRoute
{
    private PoolRoute()
    {
    }

    public sealed record Instance(Guid InstanceId) : PoolRoute;

    public sealed record Binding(Guid BindingId) : PoolRoute;

    public static implicit operator PoolRoute(Guid bindingId) => new Binding(bindingId);
}

public readonly record struct PoolCallOptions(TimeSpan? Deadline = null, string? Lane = null, string? Owner = null, PoolCallClass Class = PoolCallClass.Normal, PoolRoute? Route = null, string? Work = null)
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
