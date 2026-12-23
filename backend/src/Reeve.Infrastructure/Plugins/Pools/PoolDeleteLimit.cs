namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PoolDeleteBound : IDisposable
{
    private readonly CancellationTokenSource limit;
    private readonly CancellationTokenSource linked;
    private readonly CancellationToken request;

    internal PoolDeleteBound(TimeSpan span, TimeProvider clock, CancellationToken request)
    {
        this.request = request;
        limit = new CancellationTokenSource(span, clock);
        linked = CancellationTokenSource.CreateLinkedTokenSource(request, limit.Token);
    }

    public CancellationToken Token => linked.Token;

    public bool Expired => limit.IsCancellationRequested && !request.IsCancellationRequested;

    public void Dispose()
    {
        linked.Dispose();
        limit.Dispose();
    }
}

public sealed class PoolDeleteLimit(TimeProvider clock)
{
    public static readonly TimeSpan Span = TimeSpan.FromSeconds(53);

    public PoolDeleteBound Start(CancellationToken request) => new(Span, clock, request);
}
