using System.Collections.Concurrent;
using Reeve.Cluster;
using Reeve.Cluster.Redis;
using StackExchange.Redis;

namespace Reeve.Tests.Shared;

public sealed class FakeRedisClaims : IRedisClaims
{
    private readonly ConcurrentDictionary<string, Guid> _held = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _released = new();
    private readonly ConcurrentQueue<(string Key, TimeSpan Ttl)> _calls = new();

    public Func<string, ClaimResult?>? Script { get; set; }

    public Exception? Throw { get; set; }

    public Exception? ReleaseThrow { get; set; }

    public IReadOnlyCollection<string> Released => _released;

    public IReadOnlyCollection<(string Key, TimeSpan Ttl)> Calls => _calls;

    public Task<ClaimResult> ClaimAsync(string key, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _calls.Enqueue((key, ttl));
        if (Throw is not null)
        {
            throw Throw;
        }

        if (Script?.Invoke(key) is { } scripted)
        {
            return Task.FromResult(scripted);
        }

        var token = Guid.NewGuid();
        return Task.FromResult<ClaimResult>(_held.TryAdd(key, token) ? new ClaimResult.Won(token) : new ClaimResult.Lost("peer"));
    }

    public Task<bool> ReleaseAsync(string key, Guid token, CancellationToken cancellationToken = default)
    {
        _released.Enqueue(key);
        if (ReleaseThrow is not null)
        {
            throw ReleaseThrow;
        }

        return Task.FromResult(_held.TryGetValue(key, out var held) && held == token && _held.TryRemove(key, out _));
    }

    public Task<RedisEffectResult> ExecuteAsync(string key, Guid token, Action<ITransaction> effect, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("A window claim carries no effect.");
}

public sealed class RedisBackedClaims(IConnectionMultiplexer redis) : IRedisClaims
{
    public const string KeyPrefix = "test-claims:";

    public async Task<ClaimResult> ClaimAsync(string key, TimeSpan ttl, CancellationToken cancellationToken = default)
    {
        var won = await redis.GetDatabase()
            .StringSetAsync(KeyPrefix + key, "1", ttl, false, When.NotExists, CommandFlags.None).ConfigureAwait(false);
        return won ? new ClaimResult.Won(Guid.NewGuid()) : new ClaimResult.Lost("peer");
    }

    public Task<bool> ReleaseAsync(string key, Guid token, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("A window claim is never released.");

    public Task<RedisEffectResult> ExecuteAsync(string key, Guid token, Action<ITransaction> effect, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("A window claim carries no effect.");
}
