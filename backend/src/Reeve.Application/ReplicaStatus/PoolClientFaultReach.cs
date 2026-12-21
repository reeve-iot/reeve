namespace Reeve.Application.ReplicaStatus;

public enum PoolClientReach
{
    Connected,
    NotConnected,
}

public static class PoolClientFaultReach
{
    public static PoolClientReach Of(PoolClientFaultKind kind) => kind switch
    {
        PoolClientFaultKind.BuildMismatch => PoolClientReach.Connected,
        PoolClientFaultKind.NoGateway
            or PoolClientFaultKind.GatewayUnreachable
            or PoolClientFaultKind.MembershipUnreadable
            or PoolClientFaultKind.ClientNotCreated
            or PoolClientFaultKind.CertificateRefused => PoolClientReach.NotConnected,
        _ => PoolClientReach.NotConnected,
    };

    public static PoolClientReach Reach(this PoolClientFaultStatus fault) => Of(fault.Kind);
}
