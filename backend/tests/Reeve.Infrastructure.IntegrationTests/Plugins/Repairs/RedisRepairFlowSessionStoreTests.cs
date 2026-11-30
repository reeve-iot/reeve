using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Repairs;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins.Repairs;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Repairs;

[Collection("RedisIntegration")]
public sealed class RedisRepairFlowSessionStoreTests : IAsyncLifetime
{
    private readonly RedisContainerFixture _redisFixture;
    private IConnectionMultiplexer _replicaA = null!;
    private IConnectionMultiplexer _replicaB = null!;

    public RedisRepairFlowSessionStoreTests(RedisContainerFixture redisFixture)
    {
        _redisFixture = redisFixture;
    }

    public async ValueTask InitializeAsync()
    {
        _replicaA = await _redisFixture.ConnectAsync();
        _replicaB = await _redisFixture.ConnectAsync();
    }

    public ValueTask DisposeAsync()
    {
        _replicaA.Dispose();
        _replicaB.Dispose();
        return ValueTask.CompletedTask;
    }

    private static RedisRepairFlowSessionStore StoreOn(IConnectionMultiplexer multiplexer) =>
        new(multiplexer, NullLogger<RedisRepairFlowSessionStore>.Instance);

    private static RepairFlowSession MakeSession(
        string flowId,
        Guid userId,
        Dictionary<string, Dictionary<string, object?>>? priorAnswers = null,
        ReplicaProcess? owner = null) =>
        new()
        {
            FlowId = flowId,
            UserId = userId,
            IssueId = Guid.NewGuid(),
            PluginInstanceId = Guid.NewGuid(),
            PluginTypeId = "matter",
            RepairFlowId = "reinterview_node",
            CurrentStepId = "confirm-reinterview",
            PriorStepAnswers = priorAnswers ?? new(StringComparer.Ordinal),
            LastTouchedAtUtc = DateTimeOffset.UtcNow,
            Owner = owner,
        };

    [Fact]
    public void SessionKey_produces_expected_format()
    {
        RedisRepairFlowSessionStore.SessionKey("abc123").Should().Be("repairflow:abc123");
    }

    [Fact]
    public async Task Session_set_on_one_replica_is_readable_on_another_over_shared_redis()
    {
        var userId = Guid.NewGuid();
        var flowId = "cross-" + Guid.NewGuid();
        var answers = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal)
        {
            ["confirm-reinterview"] = new(StringComparer.Ordinal)
            {
                ["ack"] = true,
                ["note"] = "battery lost",
            },
        };

        var replicaAProcess = new ReplicaProcess("replica-a", Guid.NewGuid());
        var replicaAStore = StoreOn(_replicaA);
        var replicaBStore = StoreOn(_replicaB);

        await replicaAStore.CreateAsync(MakeSession(flowId, userId, answers, owner: replicaAProcess), CancellationToken.None);

        var loaded = await replicaBStore.GetAsync(flowId, CancellationToken.None);

        loaded.Should().NotBeNull("a repair-flow session started on replica A must be resumable on replica B");
        loaded!.FlowId.Should().Be(flowId);
        loaded.UserId.Should().Be(userId);
        loaded.PluginTypeId.Should().Be("matter");
        loaded.RepairFlowId.Should().Be("reinterview_node");
        loaded.CurrentStepId.Should().Be("confirm-reinterview");
        loaded.Owner.Should().Be(replicaAProcess,
            "the owner must survive the cross-replica hop, or replica B cannot forward the submit to it");

        loaded.PriorStepAnswers.Should().ContainKey("confirm-reinterview");
        var step = loaded.PriorStepAnswers["confirm-reinterview"];
        step.Should().ContainKey("ack").And.ContainKey("note");
        step["note"]!.ToString().Should().Be("battery lost",
            "non-sensitive answer values must round-trip through the Redis JSON payload");

        var raw = await _replicaB.GetDatabase().StringGetAsync(RedisRepairFlowSessionStore.SessionKey(flowId));
        raw.IsNullOrEmpty.Should().BeFalse("the session must be stored under repairflow:{flowId}");
    }

    [Fact]
    public async Task A_new_session_is_created_with_its_sliding_ttl()
    {
        var store = StoreOn(_replicaA);
        var flowId = "ttl-" + Guid.NewGuid();

        await store.CreateAsync(MakeSession(flowId, Guid.NewGuid()), CancellationToken.None);

        var ttl = await _replicaA.GetDatabase().KeyTimeToLiveAsync(RedisRepairFlowSessionStore.SessionKey(flowId));
        ttl.Should().NotBeNull("CreateAsync must apply a TTL on every write — no unbounded growth");
        ttl!.Value.Should().BeGreaterThan(TimeSpan.Zero)
            .And.BeLessThanOrEqualTo(RedisRepairFlowSessionStore.SessionTtl + TimeSpan.FromSeconds(2),
                "the session TTL is the 15-minute sliding window, refreshed on every Set");
    }

    [Fact]
    public async Task GetAsync_returns_null_for_unknown_flow()
    {
        var store = StoreOn(_replicaA);
        (await store.GetAsync("nonexistent-" + Guid.NewGuid(), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task RemoveAsync_on_one_replica_makes_it_missing_on_both()
    {
        var flowId = "remove-" + Guid.NewGuid();
        var replicaAStore = StoreOn(_replicaA);
        var replicaBStore = StoreOn(_replicaB);

        await replicaAStore.CreateAsync(MakeSession(flowId, Guid.NewGuid()), CancellationToken.None);
        (await replicaBStore.GetAsync(flowId, CancellationToken.None)).Should().NotBeNull("precondition: set is visible");

        await replicaBStore.RemoveAsync(flowId, CancellationToken.None);

        (await replicaAStore.GetAsync(flowId, CancellationToken.None)).Should().BeNull("Remove must delete the shared key");
        (await replicaBStore.GetAsync(flowId, CancellationToken.None)).Should().BeNull();
        var raw = await _replicaA.GetDatabase().StringGetAsync(RedisRepairFlowSessionStore.SessionKey(flowId));
        raw.IsNullOrEmpty.Should().BeTrue("the session key must be gone from Redis after Remove");
    }

    [Fact]
    public async Task A_session_set_after_it_was_removed_on_another_replica_is_not_recreated()
    {
        var flowId = "gone-" + Guid.NewGuid();
        var storeA = StoreOn(_replicaA);
        var storeB = StoreOn(_replicaB);

        await storeA.CreateAsync(MakeSession(flowId, Guid.NewGuid()), CancellationToken.None);
        var read = await storeA.GetAsync(flowId, CancellationToken.None);
        await storeB.RemoveAsync(flowId, CancellationToken.None);

        var act = async () => await storeA.SetAsync(read! with { CurrentStepId = "next" }, new ReplicaProcess("a", Guid.NewGuid()), CancellationToken.None);

        await act.Should().ThrowAsync<RepairFlowNotFoundException>();
        (await storeA.GetAsync(flowId, CancellationToken.None)).Should().BeNull();
        (await storeB.GetAsync(flowId, CancellationToken.None)).Should().BeNull();
    }
}
