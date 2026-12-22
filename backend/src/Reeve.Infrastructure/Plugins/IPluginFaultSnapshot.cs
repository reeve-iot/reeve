using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Plugins;

public sealed record StandingPluginFault(Guid InstanceId, string PluginTypeId, string Message, string? AwayPoolId);

internal readonly record struct StandingFault(string PluginTypeId, string ErrorMessage, string? AwayPoolId = null);

public interface IPluginFaultSnapshot
{
    IReadOnlyList<FaultedPluginStatus> Faulted();

    IReadOnlyList<StandingPluginFault> StandingFaults();

    IReadOnlyList<SecretWaitStatus> WaitingForSecret();

    Task<IReadOnlyList<PluginInstanceHealthStatus>> HealthAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<PluginInstanceHealthStatus>> HealthOfAsync(
        IReadOnlyCollection<Guid> instanceIds, CancellationToken cancellationToken);
}
