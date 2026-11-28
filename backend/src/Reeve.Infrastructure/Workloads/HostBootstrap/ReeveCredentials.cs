namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public static class ReeveCredentials
{
    public const string GatewayToken = "gateway-token";

    public const string GatewayTokenEnv = "REEVE_WORKLOAD_TOKEN";

    public static readonly IReadOnlyList<Reeve.Workloads.Abstractions.Domain.DesiredSpec.ProvisionedCredential> Provisioned =
        [new(GatewayToken, GatewayTokenEnv)];
}
