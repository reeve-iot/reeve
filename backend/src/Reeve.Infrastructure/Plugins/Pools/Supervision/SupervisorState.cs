using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal enum SupervisorState
{
    Starting,
    Running,
    Stopping,
    BackingOff,
    Refused,
    Unknown,
    PoolUnreachable,
}

internal static class SupervisorStates
{
    public static SupervisorState? Of(InstanceState state) => state switch
    {
        InstanceState.Starting => SupervisorState.Starting,
        InstanceState.Running => SupervisorState.Running,
        InstanceState.Stopping => SupervisorState.Stopping,
        InstanceState.Stopped => null,
        InstanceState.Failed failed => OfFault(failed.Fault.Code),
        _ => throw new InvalidOperationException($"The instance state {state.GetType().Name} is not a known case."),
    };

    private static SupervisorState OfFault(string code) =>
        InstanceFaults.IsRefusal(code) ? SupervisorState.Refused
        : InstanceFaults.IsUnknownOutcome(code) ? SupervisorState.Unknown
        : SupervisorState.BackingOff;
}
