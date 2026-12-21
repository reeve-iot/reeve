namespace Reeve.Application.ReplicaStatus;

public abstract record PoolReplicaWatch
{
    public static readonly TimeSpan DegradedAfter = TimeSpan.FromMinutes(2);

    private PoolReplicaWatch()
    {
    }

    public sealed record Unobserved : PoolReplicaWatch;

    public sealed record Full : PoolReplicaWatch;

    public sealed record ShortSince(DateTimeOffset Since, int Active, int Replicas) : PoolReplicaWatch;

    public sealed record Degraded(DateTimeOffset Since, int Active, int Replicas) : PoolReplicaWatch;

    public static PoolReplicaWatch Of(PoolSilos silos, int replicas, PoolReplicaWatch previous, DateTimeOffset now) => silos switch
    {
        PoolSilos.Counted { Active: var active } when active >= replicas => new Full(),
        PoolSilos.Counted { Active: var active } => Aged(SinceOf(previous) ?? now, active, replicas, now),
        PoolSilos.Unreadable => Kept(previous, now),
        _ => throw new InvalidOperationException($"The pool silos {silos.GetType().Name} are not a known case."),
    };

    private static DateTimeOffset? SinceOf(PoolReplicaWatch watch) => watch switch
    {
        ShortSince waiting => waiting.Since,
        Degraded degraded => degraded.Since,
        Unobserved or Full => null,
        _ => throw new InvalidOperationException($"The pool replica watch {watch.GetType().Name} is not a known case."),
    };

    private static PoolReplicaWatch Kept(PoolReplicaWatch previous, DateTimeOffset now) => previous switch
    {
        ShortSince waiting => Aged(waiting.Since, waiting.Active, waiting.Replicas, now),
        Unobserved or Full or Degraded => previous,
        _ => throw new InvalidOperationException($"The pool replica watch {previous.GetType().Name} is not a known case."),
    };

    private static PoolReplicaWatch Aged(DateTimeOffset since, int active, int replicas, DateTimeOffset now) =>
        now - since > DegradedAfter ? new Degraded(since, active, replicas) : new ShortSince(since, active, replicas);
}
