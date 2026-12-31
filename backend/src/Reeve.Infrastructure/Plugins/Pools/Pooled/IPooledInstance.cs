using System.Text.Json.Serialization.Metadata;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal interface IPooledInstance : IReevePlugin
{
    Guid InstanceId { get; }

    PoolReplicaId? BoundReplica { get; }

    string? PoolForFailures { get; }

    string PluginTypeId { get; }

    PoolFailures Failures { get; }

    PooledCallBudgets Budgets { get; }

    InstanceFacts Facts { get; }

    IReadOnlySet<string> Contracts { get; }

    TimeSpan ContractBound { get; }

    PooledMenu Menu { get; }

    TimeProvider TimeProvider { get; }

    Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        CancellationToken cancellationToken);

    Task<TResponse> CallWorkloadFrameAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        CancellationToken cancellationToken);

    Task<TResponse> CallWorkloadFrameOfThisIncarnationAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        CancellationToken cancellationToken);
}
