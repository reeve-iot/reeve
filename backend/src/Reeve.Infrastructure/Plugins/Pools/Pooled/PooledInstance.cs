using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal abstract class PooledInstance : IPooledInstance, IPluginCapabilitySource
{
    private static readonly InstanceFacts NoFacts = new(null, null, null, null);

    private static readonly IReadOnlySet<string> NoContracts = new HashSet<string>(StringComparer.Ordinal);

    protected readonly string pluginTypeId;
    protected readonly IPoolAssignments assignments;
    protected readonly PoolFailures failures;
    protected readonly TimeProvider timeProvider;
    protected volatile string? poolId;

    private readonly TimeSpan contractBound;

    protected PooledInstance(
        Guid instanceId,
        string pluginTypeId,
        IPoolAssignments assignments,
        PoolFailures failures,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        TimeSpan contractBound,
        PooledCallBudgets budgets,
        RemoteMenu? remoteMenu)
    {
        InstanceId = instanceId;
        this.pluginTypeId = pluginTypeId;
        this.assignments = assignments;
        this.failures = failures;
        this.timeProvider = timeProvider;
        this.contractBound = contractBound;
        Budgets = budgets;
        Menu = new PooledMenu(ReadMenuAsync, loggerFactory.CreateLogger<PooledMenu>(), instanceId, remoteMenu, timeProvider);
    }

    public Guid InstanceId { get; }

    public abstract PoolReplicaId? BoundReplica { get; }

    internal string? PoolId => poolId;

    public PoolFailures Failures => failures;

    public string? PoolForFailures => poolId ?? assignments.PoolOf(pluginTypeId);

    public string PluginTypeId => pluginTypeId;

    public PooledMenu Menu { get; }

    public TimeSpan ContractBound => contractBound;

    public PooledCallBudgets Budgets { get; }

    public InstanceFacts Facts => Exposure?.Facts ?? NoFacts;

    public IReadOnlySet<string> Contracts => Exposure?.Contracts ?? NoContracts;

    public TimeProvider TimeProvider => timeProvider;

    protected abstract PooledExposure? Exposure { get; }

    protected abstract IPooledFunnel Funnel { get; }

    public abstract Task StartAsync(CancellationToken cancellationToken);

    public abstract Task StopAsync(CancellationToken cancellationToken);

    public abstract ValueTask DisposeAsync();

    public abstract PluginHealthReport GetHealth();

    internal string? AssignedElsewhere()
    {
        if (poolId is not { } bound)
        {
            return null;
        }

        var assigned = assignments.PoolOf(pluginTypeId);
        return string.Equals(assigned, bound, StringComparison.Ordinal) ? null : assigned;
    }

    internal bool Has(string contract) => Contracts.Contains(contract);

    public T? TryGetCapability<T>()
        where T : class =>
        Exposure?.TryGetCapability<T>(this);

    public Task<TResponse> CallAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        CancellationToken cancellationToken) =>
        MappedAsync(Funnel.CallAsync(
            target, request, requestInfo, responseInfo, deadline, PoolOwners.Instance(InstanceId), PoolCallClass.Normal, cancellationToken));

    public Task<TResponse> CallWorkloadFrameAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        CancellationToken cancellationToken) =>
        MappedAsync(Funnel.CallAsync(
            target, request, requestInfo, responseInfo, deadline, PoolOwners.Instance(InstanceId), PoolCallClass.WorkloadFrame, cancellationToken));

    public Task<TResponse> CallWorkloadFrameOfThisIncarnationAsync<TRequest, TResponse>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        TimeSpan deadline,
        CancellationToken cancellationToken) =>
        MappedAsync(Funnel.CallThisIncarnationAsync(
            target, request, requestInfo, responseInfo, deadline, PoolOwners.Instance(InstanceId), PoolCallClass.WorkloadFrame, cancellationToken));

    protected async Task<TResponse> MappedAsync<TResponse>(Task<TResponse> call)
    {
        try
        {
            return await call.ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            throw failures.Map(exception, PoolForFailures, pluginTypeId);
        }
    }

    private Task<InstanceMenu> ReadMenuAsync(CancellationToken cancellationToken) =>
        CallAsync(
            LifecycleTargets.Menu,
            new InstanceRef(InstanceId),
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.InstanceMenu,
            PoolDeadlines.Call,
            cancellationToken);
}
