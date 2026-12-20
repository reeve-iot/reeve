using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public abstract record PoolLink
{
    private PoolLink()
    {
    }

    public sealed record Connecting : PoolLink;

    public sealed record Connected : PoolLink;

    public sealed record Ended(string Reason) : PoolLink;
}

public abstract record PoolClientState
{
    private PoolClientState()
    {
    }

    public abstract PoolClientFaultKind? Fault { get; }

    public abstract string Describe();

    public sealed record Connecting : PoolClientState
    {
        public override PoolClientFaultKind? Fault => null;

        public override string Describe() => "the client is still connecting";
    }

    public sealed record Connected : PoolClientState
    {
        public override PoolClientFaultKind? Fault => null;

        public override string Describe() => "the client is connected";
    }

    public sealed record NoGateway : PoolClientState
    {
        public override PoolClientFaultKind? Fault => PoolClientFaultKind.NoGateway;

        public override string Describe() => "the pool has no active gateway";
    }

    public sealed record Unreachable(IReadOnlyList<string> Gateways) : PoolClientState
    {
        public override PoolClientFaultKind? Fault => PoolClientFaultKind.GatewayUnreachable;

        public override string Describe() => $"the gateway {string.Join(", ", Gateways)} cannot be reached";
    }

    public sealed record Refused(string Reason) : PoolClientState
    {
        public override PoolClientFaultKind? Fault => PoolClientFaultKind.CertificateRefused;

        public override string Describe() => $"the certificate of a silo was refused: {Reason}";
    }

    public sealed record BuildMismatch(string Expected, string Actual) : PoolClientState
    {
        public override PoolClientFaultKind? Fault => PoolClientFaultKind.BuildMismatch;

        public override string Describe() => $"the pool runs build {Actual}, this backend runs build {Expected}";
    }

    public sealed record Unreadable(string Reason) : PoolClientState
    {
        public override PoolClientFaultKind? Fault => PoolClientFaultKind.MembershipUnreadable;

        public override string Describe() => $"the membership of the pool cannot be read: {Reason}";
    }

    public sealed record NotCreated(string Reason) : PoolClientState
    {
        public override PoolClientFaultKind? Fault => PoolClientFaultKind.ClientNotCreated;

        public override string Describe() => $"the client could not be created: {Reason}";
    }

    public static PoolClientState Of(PoolRows rows, PoolLink link, string? refusal) => (link, rows) switch
    {
        (PoolLink.Ended ended, _) => new NotCreated(ended.Reason),
        (_, PoolRows.Mismatch mismatch) => new BuildMismatch(mismatch.Expected, mismatch.Actual),
        (PoolLink.Connected, _) => new Connected(),
        (_, PoolRows.Unread) => new Connecting(),
        (_, PoolRows.NoGateway) => new NoGateway(),
        (_, PoolRows.Gateways) when refusal is not null => new Refused(refusal),
        (_, PoolRows.Gateways gateways) => new Unreachable([.. gateways.Items.Select(gateway => gateway.Display)]),
        (_, PoolRows.Unreadable unreadable) => new Unreadable(unreadable.Reason),
        _ => throw new InvalidOperationException($"The pool rows {rows.GetType().Name} are not a known case."),
    };
}

public sealed record PoolClientStatus(PoolClientState State, DateTimeOffset Since);
