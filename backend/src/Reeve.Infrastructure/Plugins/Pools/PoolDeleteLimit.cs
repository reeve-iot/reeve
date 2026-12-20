using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Supervision;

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

public sealed class PoolDeleteLimit(IOptions<ClusterOptions> cluster, TimeProvider clock)
{
    public TimeSpan Span => (cluster.Value.ActionTimeBudget ?? PoolOperations.DefaultActionBudget) - PoolOperations.Margin;

    public PoolDeleteBound Start(CancellationToken request) => new(Span, clock, request);
}
