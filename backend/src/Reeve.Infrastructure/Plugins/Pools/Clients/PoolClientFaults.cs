using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public static class PoolClientFaults
{
    public static PoolClientFaultStatus? Of(string poolId, PoolClientStatus status) => status.State switch
    {
        PoolClientState.Connected { Builds: PoolBuildSpread.LastingMismatch lasting } => new PoolClientFaultStatus(poolId, PoolClientFaultKind.BuildMismatch, lasting.Since, [], null, lasting.Difference.Expected, lasting.Difference.Actual),
        PoolClientState.Connecting or PoolClientState.Connected => null,
        PoolClientState.NoGateway => new PoolClientFaultStatus(poolId, PoolClientFaultKind.NoGateway, status.Since, []),
        PoolClientState.Unreachable unreachable => new PoolClientFaultStatus(poolId, PoolClientFaultKind.GatewayUnreachable, status.Since, unreachable.Gateways),
        PoolClientState.Unreadable unreadable => new PoolClientFaultStatus(poolId, PoolClientFaultKind.MembershipUnreadable, status.Since, [], unreadable.Reason),
        PoolClientState.Refused refused => new PoolClientFaultStatus(poolId, PoolClientFaultKind.CertificateRefused, status.Since, [], refused.Reason),
        PoolClientState.NotCreated notCreated => new PoolClientFaultStatus(poolId, PoolClientFaultKind.ClientNotCreated, status.Since, [], notCreated.Reason),
        _ => throw new InvalidOperationException($"The pool client state {status.State.GetType().Name} is not a known case."),
    };
}
