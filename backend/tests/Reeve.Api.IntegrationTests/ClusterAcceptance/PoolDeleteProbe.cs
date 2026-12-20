using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class PoolDeleteProbe
{
    public static readonly TimeSpan ActionBudget = TimeSpan.FromSeconds(10);

    private readonly List<SiloStatus> statuses = [];
    private int hangNext;
    private int failAfter;
    private PoolDeleteLimit? limit;

    public FakeTimeProvider Clock { get; } = new();

    public TaskCompletionSource Hanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PoolDeleteLimit Limit => limit ??= new PoolDeleteLimit(Options.Create(new Reeve.Cluster.ClusterOptions { ActionTimeBudget = ActionBudget }), Clock);

    public void FailAfterNextErasure() => Interlocked.Exchange(ref failAfter, 1);

    public void HangNextWithdrawal() => Interlocked.Exchange(ref hangNext, 1);

    public IReadOnlyList<SiloStatus> StatusesWhenWithdrawn
    {
        get
        {
            lock (statuses)
            {
                return [.. statuses];
            }
        }
    }

    public void Install(IServiceCollection services)
    {
        services.AddSingleton(Limit);
        services.AddSingleton<IPoolClusterErasure>(sp => new FailingAfter(
            new PoolClusterErasure(sp.GetRequiredService<PoolClusterStores>(), sp.GetRequiredService<IPoolClientWithdrawal>()), this));
        services.AddSingleton<IPoolClientWithdrawal>(sp => new Spy(
            sp.GetRequiredService<PoolClients>(), sp.GetRequiredService<PoolClusterStores>(), this));
    }

    private sealed class FailingAfter(IPoolClusterErasure inner, PoolDeleteProbe probe) : IPoolClusterErasure
    {
        public async Task EraseAsync(string poolId, CancellationToken cancellationToken)
        {
            await inner.EraseAsync(poolId, cancellationToken);
            if (Interlocked.Exchange(ref probe.failAfter, 0) == 1)
            {
                throw PoolRequestRefusals.PoolDeleteTimedOut(poolId, probe.Limit.Span);
            }
        }
    }

    private sealed class Spy(PoolClients real, PoolClusterStores stores, PoolDeleteProbe probe) : IPoolClientWithdrawal
    {
        public async Task WithdrawAsync(string poolId, CancellationToken cancellationToken)
        {
            var table = await stores.MembershipAsync(new PoolScope(poolId));
            var rows = await table.ReadAllOrEmptyAsync(cancellationToken);
            lock (probe.statuses)
            {
                probe.statuses.AddRange(rows.Members.Select(row => row.Item1.Status));
            }

            if (Interlocked.Exchange(ref probe.hangNext, 0) == 1)
            {
                probe.Hanging.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            await real.WithdrawAsync(poolId, cancellationToken);
        }
    }
}
