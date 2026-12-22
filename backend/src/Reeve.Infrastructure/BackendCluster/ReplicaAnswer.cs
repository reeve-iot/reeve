namespace Reeve.Infrastructure.BackendCluster;

public abstract record ReplicaAnswer<T>
{
    private ReplicaAnswer()
    {
    }

    public sealed record Answered(T Value) : ReplicaAnswer<T>;

    public sealed record Gone : ReplicaAnswer<T>;

    public sealed record NoAnswer : ReplicaAnswer<T>;
}
