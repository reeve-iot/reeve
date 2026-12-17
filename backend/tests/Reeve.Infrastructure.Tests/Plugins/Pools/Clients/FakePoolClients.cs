using NSubstitute;
using Orleans;
using Reeve.Infrastructure.Plugins.Pools.Clients;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

internal sealed class FakePoolClient(string poolId, string fingerprint, DateTimeOffset now) : IPoolClient
{
    public string PoolId { get; } = poolId;

    public string Fingerprint { get; } = fingerprint;

    public bool Disposed { get; private set; }

    public IClusterClient Client { get; } = Substitute.For<IClusterClient>();

    public PoolClientStatus Status { get; set; } = new(new PoolClientState.Connecting(), now);

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakePoolClientFactory(TimeProvider clock) : IPoolClientFactory
{
    private readonly List<FakePoolClient> created = [];

    public IReadOnlyList<FakePoolClient> Created
    {
        get
        {
            lock (created)
            {
                return [.. created];
            }
        }
    }

    public Func<string, Exception?> Refusal { get; set; } = _ => null;

    public Task<IPoolClient> CreateAsync(string poolId, string tokenFingerprint, CancellationToken cancellationToken)
    {
        if (Refusal(poolId) is { } refusal)
        {
            return Task.FromException<IPoolClient>(refusal);
        }

        var client = new FakePoolClient(poolId, tokenFingerprint, clock.GetUtcNow());
        lock (created)
        {
            created.Add(client);
        }

        return Task.FromResult<IPoolClient>(client);
    }
}
