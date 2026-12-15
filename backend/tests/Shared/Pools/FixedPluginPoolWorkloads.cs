using Microsoft.AspNetCore.DataProtection;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Plugins.Pools.External;

namespace Reeve.Tests.Shared;

public sealed class FixedPluginPoolWorkloads : IPluginPoolWorkloads
{
    private readonly Dictionary<Guid, PluginPoolWorkload> workloads = [];

    public static PoolTokenProtector Tokens() => new(new EphemeralDataProtectionProvider());

    public FixedPluginPoolWorkloads With(Guid workloadInstanceId, PluginPoolWorkload workload)
    {
        workloads[workloadInstanceId] = workload;
        return this;
    }

    public Task<PluginPoolWorkload> FindAsync(Guid workloadInstanceId, CancellationToken cancellationToken) =>
        Task.FromResult(workloads.GetValueOrDefault(workloadInstanceId, PluginPoolWorkload.NotAPool));
}
