namespace Reeve.Infrastructure.Cluster.Generations;

public sealed class StateIdentityMemo<TFirst, TSecond, TResult>
    where TFirst : class where TSecond : class where TResult : class
{
    private sealed class Entry(TFirst first, TSecond second, TResult result)
    {
        public TFirst First { get; } = first;
        public TSecond Second { get; } = second;
        public TResult Result { get; } = result;
    }

    private readonly Func<TFirst, TSecond, TResult> build;
    private Entry? last;

    public StateIdentityMemo(Func<TFirst, TSecond, TResult> build) => this.build = build;

    public TResult Get(TFirst first, TSecond second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        var entry = Volatile.Read(ref last);
        if (entry is not null && ReferenceEquals(entry.First, first) && ReferenceEquals(entry.Second, second)) return entry.Result;
        var result = build(first, second);
        Volatile.Write(ref last, new Entry(first, second, result));
        return result;
    }
}
