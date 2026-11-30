using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("RedisIntegration")]
public sealed class RedisWorkloadPresenceStoreTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 7, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly RedisContainerFixture _redisFixture;
    private IConnectionMultiplexer _multiplexer = null!;

    public RedisWorkloadPresenceStoreTests(RedisContainerFixture redisFixture)
    {
        _redisFixture = redisFixture;
    }

    public async ValueTask InitializeAsync() => _multiplexer = await _redisFixture.ConnectAsync();

    public ValueTask DisposeAsync()
    {
        _multiplexer.Dispose();
        return ValueTask.CompletedTask;
    }

    private RedisWorkloadPresenceStore NewStore() =>
        new(new Lazy<IConnectionMultiplexer>(_multiplexer), NullLogger<RedisWorkloadPresenceStore>.Instance);

    private static WorkloadPresenceEntry Entry(Guid instanceId, string replicaId, Guid sessionId) =>
        new(instanceId, replicaId, sessionId, "spec-hash", "1.0.0", null, "1", "1", Now, Now, HeartbeatPolicy.DefaultHeartbeatSeconds);

    [Fact]
    public async Task Upsert_then_get_round_trips_the_entry()
    {
        var store = NewStore();
        var id = Guid.NewGuid();
        var entry = Entry(id, "replica-1", Guid.NewGuid());

        await store.UpsertAsync(entry);

        var read = await store.TryGetAsync(id);
        read.Should().NotBeNull();
        read!.ReplicaId.Should().Be("replica-1");
        read.SessionId.Should().Be(entry.SessionId);
        read.HeartbeatSeconds.Should().Be(HeartbeatPolicy.DefaultHeartbeatSeconds);
    }

    [Fact]
    public async Task GetAll_returns_all_upserted_entries()
    {
        var store = NewStore();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await store.UpsertAsync(Entry(a, "r1", Guid.NewGuid()));
        await store.UpsertAsync(Entry(b, "r2", Guid.NewGuid()));

        var all = await store.GetAllAsync();

        all.Select(e => e.InstanceId).Should().Contain(new[] { a, b });
    }

    [Fact]
    public async Task RemoveIfSession_only_removes_the_matching_session()
    {
        var store = NewStore();
        var id = Guid.NewGuid();
        var original = Entry(id, "r1", Guid.NewGuid());
        await store.UpsertAsync(original);

        var superseding = Entry(id, "r1", Guid.NewGuid());
        await store.UpsertAsync(superseding);

        (await store.RemoveIfSessionAsync(id, original.SessionId)).Should().BeFalse();
        (await store.TryGetAsync(id)).Should().NotBeNull();

        (await store.RemoveIfSessionAsync(id, superseding.SessionId)).Should().BeTrue();
        (await store.TryGetAsync(id)).Should().BeNull();
    }

    [Fact]
    public async Task Presence_written_by_one_instance_is_visible_to_another_sharing_redis()
    {
        var writer = NewStore();
        var reader = NewStore();
        var id = Guid.NewGuid();

        await writer.UpsertAsync(Entry(id, "replica-writer", Guid.NewGuid()));

        var seenByReader = await reader.TryGetAsync(id);
        seenByReader.Should().NotBeNull();
        seenByReader!.ReplicaId.Should().Be("replica-writer");
    }

    [Fact]
    public async Task Remove_clears_both_the_entry_and_the_index_member()
    {
        var store = NewStore();
        var id = Guid.NewGuid();
        await store.UpsertAsync(Entry(id, "r1", Guid.NewGuid()));

        await store.RemoveAsync(id);

        (await store.TryGetAsync(id)).Should().BeNull();
        (await store.GetAllAsync()).Select(e => e.InstanceId).Should().NotContain(id);
    }
}
