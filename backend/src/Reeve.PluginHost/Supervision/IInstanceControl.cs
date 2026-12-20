using Orleans;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.PluginHost.Supervision;

internal interface IInstanceControl
{
    Task<InstanceState> StartAsync(Guid instanceId, InstanceBuild build, long generation);

    Task<InstanceState> ReloadAsync(Guid instanceId, InstanceBuild build, long generation);

    Task<InstanceState> StopAsync(Guid instanceId);
}

internal interface ISupervisorStore
{
    Task WriteAsync(SupervisorState state);
}

internal sealed class GrainInstanceControl(IGrainFactory grains, TimeProvider clock) : IInstanceControl
{
    public Task<InstanceState> StartAsync(Guid instanceId, InstanceBuild build, long generation) =>
        grains.GetGrain<IPluginInstanceGrain>(instanceId).Start(build, generation).WaitAsync(SupervisorTimings.LifecycleBudget, clock);

    public Task<InstanceState> ReloadAsync(Guid instanceId, InstanceBuild build, long generation) =>
        grains.GetGrain<IPluginInstanceGrain>(instanceId).Reload(build, generation).WaitAsync(SupervisorTimings.LifecycleBudget, clock);

    public Task<InstanceState> StopAsync(Guid instanceId) =>
        grains.GetGrain<IPluginInstanceGrain>(instanceId).Stop().WaitAsync(SupervisorTimings.LifecycleBudget, clock);
}
