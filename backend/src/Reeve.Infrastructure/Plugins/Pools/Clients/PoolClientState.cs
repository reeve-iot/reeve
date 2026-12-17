using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public enum PoolLink
{
    Connecting,
    Connected,
}

public abstract record PoolClientState
{
    private PoolClientState()
    {
    }

    public abstract PoolClientFaultKind? Fault { get; }

    public sealed record Connecting : PoolClientState
    {
        public override PoolClientFaultKind? Fault => null;
    }

    public sealed record Connected : PoolClientState
    {
        public override PoolClientFaultKind? Fault => null;
    }

    public sealed record NoGateway : PoolClientState
    {
        public override PoolClientFaultKind? Fault => PoolClientFaultKind.NoGateway;
    }

    public sealed record Unreachable(IReadOnlyList<string> Gateways) : PoolClientState
    {
        public override PoolClientFaultKind? Fault => PoolClientFaultKind.GatewayUnreachable;
    }

    public sealed record BuildMismatch(string Expected, string Actual) : PoolClientState
    {
        public override PoolClientFaultKind? Fault => PoolClientFaultKind.BuildMismatch;
    }

    public sealed record Unreadable(string Reason) : PoolClientState
    {
        public override PoolClientFaultKind? Fault => PoolClientFaultKind.MembershipUnreadable;
    }

    public sealed record NotCreated(string Reason) : PoolClientState
    {
        public override PoolClientFaultKind? Fault => PoolClientFaultKind.ClientNotCreated;
    }

    public static PoolClientState Of(PoolRows rows, PoolLink link) => rows switch
    {
        PoolRows.Mismatch mismatch => new BuildMismatch(mismatch.Expected, mismatch.Actual),
        _ when link == PoolLink.Connected => new Connected(),
        PoolRows.Unread => new Connecting(),
        PoolRows.NoGateway => new NoGateway(),
        PoolRows.Gateways gateways => new Unreachable([.. gateways.Items.Select(gateway => gateway.Display)]),
        PoolRows.Unreadable unreadable => new Unreadable(unreadable.Reason),
        _ => throw new InvalidOperationException($"The pool rows {rows.GetType().Name} are not a known case."),
    };
}

public sealed record PoolClientStatus(PoolClientState State, DateTimeOffset Since);
