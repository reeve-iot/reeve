using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Domain.DesiredSpec;

namespace Reeve.Infrastructure.Applications;

public static class PluginPoolApplication
{
    public const string TypeId = "plugin-pool";

    public const string PoolIdEnv = "REEVE_POOL_ID";

    public const string PoolTokenCredential = "pool-token";

    public const string PoolTokenEnv = "REEVE_POOL_TOKEN";

    public static readonly IReadOnlyList<ProvisionedCredential> Provisioned = [new(PoolTokenCredential, PoolTokenEnv)];

    public static IReadOnlyDictionary<string, string?>? WithReplicas(
        IReadOnlyDictionary<string, string?>? parameters, int replicas)
    {
        if (replicas == 1 && parameters?.ContainsKey(WorkloadParameterResolver.ReplicasParameterName) != true)
        {
            return parameters;
        }

        var merged = new Dictionary<string, string?>(parameters ?? new Dictionary<string, string?>(), StringComparer.Ordinal);
        if (replicas == 1)
        {
            merged.Remove(WorkloadParameterResolver.ReplicasParameterName);
        }
        else
        {
            merged[WorkloadParameterResolver.ReplicasParameterName] = replicas.ToString(CultureInfo.InvariantCulture);
        }

        return merged;
    }

    public static ResolvedEnvVar PoolIdOf(string poolId) =>
        new() { Name = PoolIdEnv, Kind = ResolvedEnvKind.Literal, Value = poolId };
}

public abstract record PoolReplicaSupport
{
    private PoolReplicaSupport()
    {
    }

    public sealed record Offered(string Provider) : PoolReplicaSupport;

    public sealed record NotOffered(string Provider) : PoolReplicaSupport;
}

public sealed record PluginPoolOfWorkload(string PoolId, string ProtectedToken);

public sealed record PluginPoolWorkload(bool IsPool, PluginPoolOfWorkload? Pool)
{
    public static readonly PluginPoolWorkload NotAPool = new(false, null);

    public static readonly PluginPoolWorkload PoolGone = new(true, null);

    public const string PoolGoneText =
        "This workload belongs to a plugin pool application whose pool no longer exists, so it is not started. Remove the application.";
}

public interface IPluginPoolWorkloads
{
    Task<PluginPoolWorkload> FindAsync(Guid workloadInstanceId, CancellationToken cancellationToken);
}

public sealed class PluginPoolWorkloads(ReeveDbContext db, IWorkloadInstanceRepository instances) : IPluginPoolWorkloads
{
    public async Task<PluginPoolWorkload> FindAsync(Guid workloadInstanceId, CancellationToken cancellationToken)
    {
        var row = await instances.GetByIdAsync(workloadInstanceId, cancellationToken).ConfigureAwait(false);
        if (row is null || !string.Equals(row.GroupId, PluginPoolApplication.TypeId, StringComparison.Ordinal))
        {
            return PluginPoolWorkload.NotAPool;
        }

        var applicationId = row.GroupInstanceId;
        var pool = await db.PluginPools.AsNoTracking()
            .Where(candidate => candidate.ApplicationId == applicationId)
            .Select(candidate => new { candidate.Id, candidate.ProtectedToken })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return pool?.ProtectedToken is { } protectedToken
            ? new PluginPoolWorkload(true, new PluginPoolOfWorkload(pool.Id, protectedToken))
            : PluginPoolWorkload.PoolGone;
    }
}
