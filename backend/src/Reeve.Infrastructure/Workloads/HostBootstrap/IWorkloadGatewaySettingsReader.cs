namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public interface IWorkloadGatewaySettingsReader
{
    Task<GatewaySettingsRow> ReadAsync(CancellationToken cancellationToken = default);
}
