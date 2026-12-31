using System.Collections.Frozen;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Devices;

public sealed record SessionLosses(IReadOnlySet<Guid> Lost, bool DeploymentsLoaded)
{
    public static SessionLosses NotLoaded { get; } = new(FrozenSet<Guid>.Empty, DeploymentsLoaded: false);
}

public sealed partial class SessionLossReader(
    IAdapterSessionPresence presence, IConfigView<DeploymentState> deployments, ILogger<SessionLossReader> logger)
{
    public async Task<SessionLosses> ReadLostAsync(IEnumerable<Guid> pluginInstanceIds, CancellationToken cancellationToken)
    {
        if (deployments.TryGet() is not { } deployment)
        {
            return SessionLosses.NotLoaded;
        }

        var lost = new HashSet<Guid>();
        foreach (var pluginInstanceId in pluginInstanceIds.Distinct())
        {
            if (await ReadAsync(deployment, pluginInstanceId, cancellationToken).ConfigureAwait(false) == AdapterSessionReading.Absent)
            {
                lost.Add(pluginInstanceId);
            }
        }

        return new SessionLosses(lost, DeploymentsLoaded: true);
    }

    private async Task<AdapterSessionReading> ReadAsync(
        DeploymentState deployment, Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        try
        {
            return await presence.ReadRememberedAsync(deployment, pluginInstanceId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogAdapterSessionReadFailed(logger, exception, pluginInstanceId);
            return AdapterSessionReading.Unknown;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The adapter session of plugin instance {InstanceId} could not be read; its devices keep their label.")]
    private static partial void LogAdapterSessionReadFailed(ILogger logger, Exception exception, Guid instanceId);
}
