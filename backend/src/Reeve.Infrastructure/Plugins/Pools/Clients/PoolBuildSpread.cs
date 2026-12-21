using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public abstract record PoolBuildSpread
{
    public static readonly TimeSpan LastingAfter = PoolClientFaultText.BuildMismatchAfter;

    private PoolBuildSpread()
    {
    }

    public abstract DateTimeOffset? FirstSeen { get; }

    public sealed record Uniform : PoolBuildSpread
    {
        public override DateTimeOffset? FirstSeen => null;
    }

    public sealed record MixedSince(DateTimeOffset Since, PoolBuildDifference Difference) : PoolBuildSpread
    {
        public override DateTimeOffset? FirstSeen => Since;
    }

    public sealed record LastingMismatch(DateTimeOffset Since, PoolBuildDifference Difference) : PoolBuildSpread
    {
        public override DateTimeOffset? FirstSeen => Since;
    }

    public static PoolBuildSpread Of(PoolRows rows, PoolBuildSpread previous, DateTimeOffset now) => rows switch
    {
        PoolRows.Gateways { Difference: { } difference } => Aged(previous.FirstSeen ?? now, difference, now),
        PoolRows.Gateways or PoolRows.NoGateway => new Uniform(),
        PoolRows.Unread or PoolRows.Unreadable => Kept(previous, now),
        _ => throw new InvalidOperationException($"The pool rows {rows.GetType().Name} are not a known case."),
    };

    private static PoolBuildSpread Kept(PoolBuildSpread previous, DateTimeOffset now) => previous switch
    {
        MixedSince mixed => Aged(mixed.Since, mixed.Difference, now),
        Uniform or LastingMismatch => previous,
        _ => throw new InvalidOperationException($"The pool build spread {previous.GetType().Name} is not a known case."),
    };

    private static PoolBuildSpread Aged(DateTimeOffset since, PoolBuildDifference difference, DateTimeOffset now) =>
        now - since > LastingAfter ? new LastingMismatch(since, difference) : new MixedSince(since, difference);
}
