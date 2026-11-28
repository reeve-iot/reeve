using Reeve.Infrastructure.Workloads.HostSettings;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public sealed class WorkloadGatewaySettingsReader(IWorkloadSettingsSnapshots source) : IWorkloadGatewaySettingsReader
{
    public async Task<GatewaySettingsRow> ReadAsync(CancellationToken cancellationToken = default)
        => (await source.SnapshotAsync(cancellationToken).ConfigureAwait(false)).Gateway;
}
