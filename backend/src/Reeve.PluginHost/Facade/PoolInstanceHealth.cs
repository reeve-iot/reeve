using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Facade;

internal static class PoolInstanceHealth
{
    public static PluginHealthReport ReportOf(InstanceHealth observed) =>
        new(StatusOf(observed.Status), observed.Message, observed.CheckedAtUtc);

    private static PluginHealthStatus StatusOf(InstanceHealthStatus status) => status switch
    {
        InstanceHealthStatus.Unknown => PluginHealthStatus.Unknown,
        InstanceHealthStatus.Healthy => PluginHealthStatus.Healthy,
        InstanceHealthStatus.Degraded => PluginHealthStatus.Degraded,
        InstanceHealthStatus.Unhealthy => PluginHealthStatus.Unhealthy,
        InstanceHealthStatus.Faulted => PluginHealthStatus.Faulted,
        InstanceHealthStatus.NotConfigured => PluginHealthStatus.NotConfigured,
        _ => throw new InvalidOperationException($"The instance health status {status} is not a known case."),
    };
}
