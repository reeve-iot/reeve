using Reeve.Application.Generations;
using Reeve.Infrastructure.Workloads.HostSettings;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public sealed class WorkloadGatewaySettingsReader(IConfigView<WorkloadSettingsSnapshot> view) : IWorkloadGatewaySettingsReader
{
    public Task<GatewaySettingsRow> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(view.Current.Gateway);
}
