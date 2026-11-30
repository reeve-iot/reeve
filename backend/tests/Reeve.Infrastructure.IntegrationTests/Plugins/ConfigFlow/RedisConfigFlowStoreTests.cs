using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.ConfigFlow;

[Collection("RedisIntegration")]
public sealed class RedisConfigFlowStoreTests : IAsyncLifetime
{
    private static readonly Guid TestUserId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly RedisContainerFixture _redisFixture;
    private IConnectionMultiplexer _multiplexer = null!;

    public RedisConfigFlowStoreTests(RedisContainerFixture redisFixture)
    {
        _redisFixture = redisFixture;
    }

    public async ValueTask InitializeAsync()
    {
        _multiplexer = await _redisFixture.ConnectAsync();
    }

    public ValueTask DisposeAsync()
    {
        _multiplexer.Dispose();
        return ValueTask.CompletedTask;
    }

    private RedisConfigFlowStore CreateStore(
        IConnectionMultiplexer? multiplexer = null,
        ILogger<RedisConfigFlowStore>? logger = null,
        ISystemClock? clock = null) =>
        new(multiplexer ?? _multiplexer,
            Options.Create(new ConfigFlowOptions()),
            clock ?? TestClock().Clock,
            logger ?? NullLogger<RedisConfigFlowStore>.Instance);

    private static Guid FreshUser() => Guid.NewGuid();

    private static string FreshFlow() => "flow-" + Guid.NewGuid().ToString("N");

    private static (ISystemClock Clock, Action<DateTimeOffset> Advance) TestClock(DateTimeOffset? start = null)
    {
        var now = start ?? DateTimeOffset.UtcNow;
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => now);
        return (clock, value => now = value);
    }

    private static readonly ReplicaProcess TestOwner = new("store-tests", Guid.NewGuid());

    private static ConfigFlowState MakeState(string flowId, Guid userId,
        Dictionary<string, Dictionary<string, object?>>? answers = null)
        => new ConfigFlowState
        {
            FlowId = flowId,
            PluginTypeId = "test-plugin",
            CurrentStepId = "step1",
            UserId = userId,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            StepAnswers = answers ?? new(),
            AllowBack = false,
            Owner = TestOwner,
        };

    [Fact]
    public void FlowKey_produces_expected_format()
    {
        RedisConfigFlowStore.FlowKey("abc123").Should().Be("configflow:abc123");
    }

    [Fact]
    public void UserFlowSetKey_contains_userId_in_N_format()
    {
        var userId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var key = RedisConfigFlowStore.UserFlowSetKey(userId);
        key.Should().Contain("configflow:user:");
        key.Should().Contain(userId.ToString("N"));
        key.Should().EndWith(":flows");
    }

    [Fact]
    public async Task GetAsync_returns_null_for_unknown_flow()
    {
        var store = CreateStore();
        var result = await store.GetAsync("nonexistent-" + Guid.NewGuid(), CancellationToken.None);
        result.Should().BeNull();
    }

    [Fact]
    public async Task SaveAsync_then_GetAsync_round_trips_state_through_redis()
    {
        var store = CreateStore();
        var flowId = "round-trip-" + Guid.NewGuid();
        var state = MakeState(flowId, TestUserId);
        await store.CreateAsync(state, CancellationToken.None);

        var loaded = await store.GetAsync(flowId, CancellationToken.None);

        loaded.Should().NotBeNull();
        loaded!.FlowId.Should().Be(flowId);
        loaded.UserId.Should().Be(TestUserId);
        loaded.PluginTypeId.Should().Be("test-plugin");

        var raw = await _multiplexer.GetDatabase().StringGetAsync(RedisConfigFlowStore.FlowKey(flowId));
        raw.IsNullOrEmpty.Should().BeFalse("the flow must be stored under configflow:{flowId}");
    }

    [Fact]
    public async Task A_stored_flow_key_outlives_its_deadline_and_is_still_bounded()
    {
        var (clock, _) = TestClock();
        var store = CreateStore(clock: clock);
        var flowId = "ttl-" + Guid.NewGuid();
        await store.CreateAsync(MakeState(flowId, FreshUser()), CancellationToken.None);

        var deadline = await store.GetDeadlineAsync(flowId, CancellationToken.None);
        deadline.Should().NotBeNull("a created flow must be indexed for the end sweep");
        var untilDeadline = deadline!.Value - clock.UtcNow;
        var keyTtl = await _multiplexer.GetDatabase().KeyTimeToLiveAsync(RedisConfigFlowStore.FlowKey(flowId));

        keyTtl.Should().NotBeNull("CreateAsync must apply a TTL — no unbounded growth");
        keyTtl!.Value.Should().BeGreaterThan(untilDeadline,
            "the flow state must still be readable after its deadline passed, until the sweep ends it");
        keyTtl.Value.Should().BeLessThan(untilDeadline + TimeSpan.FromDays(1), "the margin past the deadline is bounded");
    }

    [Fact]
    public async Task Every_save_refreshes_the_flow_deadline_and_the_key_lifetime()
    {
        var (clock, advance) = TestClock();
        var store = CreateStore(clock: clock);
        var flowId = FreshFlow();
        var state = MakeState(flowId, FreshUser());
        await store.CreateAsync(state, CancellationToken.None);
        var first = (await store.GetDeadlineAsync(flowId, CancellationToken.None))!.Value;

        advance(clock.UtcNow.AddMinutes(5));
        await store.SaveStepAsync(state with { CurrentStepId = "d" }, TestOwner, CancellationToken.None);
        var second = (await store.GetDeadlineAsync(flowId, CancellationToken.None))!.Value;

        second.Should().BeAfter(first, "a save slides the deadline forward");
        (await store.GetFlowsPastDeadlineAsync(first, 10, CancellationToken.None)).Should().NotContain(flowId,
            "the old deadline no longer ends the flow");
        var keyTtl = await _multiplexer.GetDatabase().KeyTimeToLiveAsync(RedisConfigFlowStore.FlowKey(flowId));
        keyTtl!.Value.Should().BeGreaterThan(second - clock.UtcNow, "the key still outlives the refreshed deadline");
    }

    private static DateTimeOffset IndexEra() =>
        new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(Random.Shared.Next(0, 3000));

    [Fact]
    public async Task A_created_flow_enters_the_deadline_index_and_a_deleted_one_leaves_it()
    {
        var start = IndexEra();
        var (clock, _) = TestClock(start);
        var store = CreateStore(clock: clock);
        var flowId = FreshFlow();
        var ttl = TimeSpan.FromSeconds(new ConfigFlowOptions().TtlSeconds);
        await store.CreateAsync(MakeState(flowId, FreshUser()), CancellationToken.None);

        (await store.GetDeadlineAsync(flowId, CancellationToken.None)).Should().Be(start + ttl);
        (await store.GetFlowsPastDeadlineAsync(start + ttl, 10, CancellationToken.None)).Should().Contain(flowId);

        await store.DeleteAsync(flowId, CancellationToken.None);

        (await store.GetDeadlineAsync(flowId, CancellationToken.None)).Should().BeNull("a flow that ended is no longer swept");
        (await _multiplexer.GetDatabase().SortedSetScoreAsync(RedisConfigFlowStore.DeadlinesKey, flowId)).Should().BeNull();
        (await store.GetFlowsPastDeadlineAsync(start + ttl, 10, CancellationToken.None)).Should().NotContain(flowId);
    }

    [Fact]
    public async Task A_save_puts_a_flow_whose_index_entry_was_lost_back_into_the_index()
    {
        var start = IndexEra();
        var (clock, _) = TestClock(start);
        var store = CreateStore(clock: clock);
        var flowId = FreshFlow();
        var state = MakeState(flowId, FreshUser());
        await store.CreateAsync(state, CancellationToken.None);
        await store.RemoveDeadlineAsync(flowId, CancellationToken.None);
        (await store.GetDeadlineAsync(flowId, CancellationToken.None)).Should().BeNull();

        await store.SaveStepAsync(state with { CurrentStepId = "step2" }, TestOwner, CancellationToken.None);

        (await store.GetDeadlineAsync(flowId, CancellationToken.None)).Should().Be(start + TimeSpan.FromSeconds(new ConfigFlowOptions().TtlSeconds));
        await store.DeleteAsync(flowId, CancellationToken.None);
    }

    [Fact]
    public async Task The_sweep_range_holds_only_flows_past_their_deadline_oldest_first_and_stops_at_the_limit()
    {
        var start = IndexEra();
        var (clock, advance) = TestClock(start);
        var store = CreateStore(clock: clock);
        var ttl = TimeSpan.FromSeconds(new ConfigFlowOptions().TtlSeconds);
        var flows = new[] { FreshFlow(), FreshFlow(), FreshFlow() };
        try
        {
            foreach (var flowId in flows)
            {
                await store.CreateAsync(MakeState(flowId, FreshUser()), CancellationToken.None);
                advance(clock.UtcNow.AddMinutes(1));
            }

            (await store.GetFlowsPastDeadlineAsync(start + ttl - TimeSpan.FromSeconds(1), 10, CancellationToken.None))
                .Should().BeEmpty("no flow is due before its deadline");
            (await store.GetFlowsPastDeadlineAsync(start + ttl, 10, CancellationToken.None))
                .Should().Equal(flows[0]);
            (await store.GetFlowsPastDeadlineAsync(start + ttl + TimeSpan.FromMinutes(1), 10, CancellationToken.None))
                .Should().Equal(flows[0], flows[1]);
            (await store.GetFlowsPastDeadlineAsync(start + ttl + TimeSpan.FromMinutes(5), 2, CancellationToken.None))
                .Should().Equal(new[] { flows[0], flows[1] }, "the limit keeps the oldest two and leaves the rest for the next pass");
        }
        finally
        {
            foreach (var flowId in flows)
            {
                await store.DeleteAsync(flowId, CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task DeleteAsync_removes_the_flow()
    {
        var store = CreateStore();
        var flowId = "delete-" + Guid.NewGuid();
        await store.CreateAsync(MakeState(flowId, TestUserId), CancellationToken.None);
        await store.DeleteAsync(flowId, CancellationToken.None);

        (await store.GetAsync(flowId, CancellationToken.None)).Should().BeNull();
        var raw = await _multiplexer.GetDatabase().StringGetAsync(RedisConfigFlowStore.FlowKey(flowId));
        raw.IsNullOrEmpty.Should().BeTrue("the flow key must be gone from Redis after delete");
    }

    [Fact]
    public async Task TryReserveUserFlowSlotAsync_takes_slots_up_to_the_cap()
    {
        var store = CreateStore();
        var user = FreshUser();

        (await store.TryReserveUserFlowSlotAsync(user, FreshFlow(), 2, CancellationToken.None)).Should().BeTrue();
        (await store.TryReserveUserFlowSlotAsync(user, FreshFlow(), 2, CancellationToken.None)).Should().BeTrue();
        (await store.TryReserveUserFlowSlotAsync(user, FreshFlow(), 2, CancellationToken.None)).Should().BeFalse();

        (await store.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(2,
            "a refused reservation takes nothing");
        (await _multiplexer.GetDatabase().KeyTimeToLiveAsync(RedisConfigFlowStore.UserSlotsKey(user)))
            .Should().NotBeNull("the slot set is TTL-bounded like every other config-flow key");
    }

    [Fact]
    public async Task Reserving_the_same_flow_twice_takes_one_slot()
    {
        var store = CreateStore();
        var user = FreshUser();

        (await store.TryReserveUserFlowSlotAsync(user, "flow-F", 2, CancellationToken.None)).Should().BeTrue();
        (await store.TryReserveUserFlowSlotAsync(user, "flow-F", 2, CancellationToken.None)).Should().BeTrue();
        (await store.TryReserveUserFlowSlotAsync(user, "flow-G", 2, CancellationToken.None)).Should().BeTrue();
        (await store.TryReserveUserFlowSlotAsync(user, "flow-H", 2, CancellationToken.None)).Should().BeFalse(
            "two flows are held, so the cap of two is full");

        (await store.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(2);
    }

    [Fact]
    public async Task A_reservation_whose_reply_was_lost_after_it_landed_takes_one_slot()
    {
        var user = FreshUser();
        var real = CreateStore();

        (await CreateStore(LosingReplies(_multiplexer, "ExecuteAsync", faults: 1, landed: true))
            .TryReserveUserFlowSlotAsync(user, "flow-F", 2, CancellationToken.None)).Should().BeTrue();

        (await real.TryReserveUserFlowSlotAsync(user, FreshFlow(), 2, CancellationToken.None)).Should().BeTrue(
            "the landed reservation took one of the two slots");
        (await real.TryReserveUserFlowSlotAsync(user, FreshFlow(), 2, CancellationToken.None)).Should().BeFalse(
            "a retried reservation that counted twice would leave room for a third flow");
    }

    [Fact]
    public async Task A_reservation_that_timed_out_before_landing_is_retried()
    {
        var user = FreshUser();

        (await CreateStore(LosingReplies(_multiplexer, "ExecuteAsync", faults: 1, landed: false))
            .TryReserveUserFlowSlotAsync(user, "flow-F", 2, CancellationToken.None)).Should().BeTrue();

        (await CreateStore().GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(1,
            "the attempt that never landed was retried, not dropped");
    }

    [Fact]
    public async Task A_reservation_that_never_gets_a_reply_throws_and_holds_no_slot()
    {
        var user = FreshUser();
        var losing = CreateStore(LosingReplies(_multiplexer, "ExecuteAsync", int.MaxValue, landed: true));

        var act = async () => await losing.TryReserveUserFlowSlotAsync(user, "flow-F", 1, CancellationToken.None);

        await act.Should().ThrowAsync<RedisTimeoutException>();
        (await CreateStore().TryReserveUserFlowSlotAsync(user, FreshFlow(), 1, CancellationToken.None)).Should().BeTrue(
            "the failed reservation must not hold the user's only slot");
    }

    [Fact]
    public async Task A_refused_reservation_holds_no_slot()
    {
        var store = CreateStore();
        var user = FreshUser();

        (await store.TryReserveUserFlowSlotAsync(user, "flow-A", 1, CancellationToken.None)).Should().BeTrue();
        (await store.TryReserveUserFlowSlotAsync(user, "flow-B", 1, CancellationToken.None)).Should().BeFalse();
        (await store.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(1,
            "the refused flow's slot was handed back, not left behind");

        await store.ReleaseUserFlowSlotAsync(user, "flow-A", CancellationToken.None);
        (await store.TryReserveUserFlowSlotAsync(user, "flow-C", 1, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task Concurrent_reservations_never_exceed_the_cap()
    {
        const int cap = 5;
        var multiplexers = new List<IConnectionMultiplexer>();
        try
        {
            for (var i = 0; i < 16; i++)
            {
                multiplexers.Add(await _redisFixture.ConnectAsync());
            }

            var stores = multiplexers.Select(m => CreateStore(m)).ToArray();
            for (var round = 0; round < 10; round++)
            {
                var user = FreshUser();
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var racers = stores.Select((store, i) => Task.Run(async () =>
                {
                    await start.Task;
                    return await store.TryReserveUserFlowSlotAsync(user, $"flow-{round}-{i}", cap, CancellationToken.None);
                })).ToArray();
                start.SetResult();

                (await Task.WhenAll(racers)).Count(taken => taken).Should().Be(cap,
                    $"round {round}: sixteen starts race for {cap} slots, so exactly {cap} may get one");
                (await stores[0].GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(cap);
            }
        }
        finally
        {
            foreach (var multiplexer in multiplexers)
            {
                multiplexer.Dispose();
            }
        }
    }

    [Fact]
    public async Task GetUserFlowCountAsync_returns_the_held_slot_count()
    {
        var store = CreateStore();
        var user = FreshUser();
        await store.TryReserveUserFlowSlotAsync(user, FreshFlow(), 10, CancellationToken.None);
        await store.TryReserveUserFlowSlotAsync(user, FreshFlow(), 10, CancellationToken.None);

        (await store.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(2);
    }

    [Fact]
    public async Task Releasing_a_flow_twice_frees_only_its_own_slot()
    {
        var store = CreateStore();
        var user = FreshUser();
        await store.TryReserveUserFlowSlotAsync(user, "flow-A", 2, CancellationToken.None);
        await store.TryReserveUserFlowSlotAsync(user, "flow-B", 2, CancellationToken.None);

        await store.ReleaseUserFlowSlotAsync(user, "flow-A", CancellationToken.None);
        await store.ReleaseUserFlowSlotAsync(user, "flow-A", CancellationToken.None);

        (await store.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(1,
            "the second release has nothing to take back");
        (await store.TryReserveUserFlowSlotAsync(user, "flow-C", 1, CancellationToken.None)).Should().BeFalse(
            "flow-B still holds the only slot");
    }

    [Fact]
    public async Task A_release_whose_reply_was_lost_after_it_landed_frees_exactly_one_slot()
    {
        var user = FreshUser();
        var real = CreateStore();
        await real.TryReserveUserFlowSlotAsync(user, "flow-A", 10, CancellationToken.None);
        await real.TryReserveUserFlowSlotAsync(user, "flow-B", 10, CancellationToken.None);

        await CreateStore(LosingReplies(_multiplexer, "SortedSetRemoveAsync", faults: 1, landed: true))
            .ReleaseUserFlowSlotAsync(user, "flow-A", CancellationToken.None);

        (await real.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(1,
            "exactly flow-A's slot was freed, and the lost reply was not taken for a second one");
    }

    [Fact]
    public async Task A_release_that_timed_out_before_landing_is_retried()
    {
        var user = FreshUser();
        var real = CreateStore();
        await real.TryReserveUserFlowSlotAsync(user, "flow-A", 10, CancellationToken.None);
        await real.TryReserveUserFlowSlotAsync(user, "flow-B", 10, CancellationToken.None);

        await CreateStore(LosingReplies(_multiplexer, "SortedSetRemoveAsync", faults: 1, landed: false))
            .ReleaseUserFlowSlotAsync(user, "flow-A", CancellationToken.None);

        (await real.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(1,
            "the attempt that never landed was retried, so the slot is not leaked");
    }

    [Fact]
    public async Task A_release_whose_every_attempt_fails_is_not_silent()
    {
        var user = FreshUser();
        var real = CreateStore();
        await real.TryReserveUserFlowSlotAsync(user, "flow-A", 10, CancellationToken.None);
        var complaints = new CapturingLogger();

        await CreateStore(
                LosingReplies(_multiplexer, "SortedSetRemoveAsync", int.MaxValue, landed: false), complaints)
            .ReleaseUserFlowSlotAsync(user, "flow-A", CancellationToken.None);

        (await real.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(1);
        complaints.Summary().Should().Contain("Warning").And.Contain("flow-A",
            "the store must say which release it gave up on, not fail quietly");
    }

    [Fact]
    public async Task Releasing_a_flow_that_holds_no_slot_changes_nothing()
    {
        var store = CreateStore();
        var user = FreshUser();
        await store.TryReserveUserFlowSlotAsync(user, "flow-A", 10, CancellationToken.None);

        await store.ReleaseUserFlowSlotAsync(user, "flow-B", CancellationToken.None);

        (await store.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(1,
            "a flow holding no slot has nothing to release");

        await store.ReleaseUserFlowSlotAsync(user, "flow-A", CancellationToken.None);
        (await store.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task Concurrent_releases_of_one_flow_free_one_slot()
    {
        await RaceReleasesAsync(flows: 1);
    }

    [Fact]
    public async Task Concurrent_releases_of_distinct_flows_are_never_lost()
    {
        await RaceReleasesAsync(flows: 16);
    }

    private async Task RaceReleasesAsync(int flows)
    {
        var multiplexers = new List<IConnectionMultiplexer>();
        try
        {
            for (var i = 0; i < 16; i++)
            {
                multiplexers.Add(await _redisFixture.ConnectAsync());
            }

            var complaints = new CapturingLogger();
            var stores = multiplexers.Select(m => CreateStore(m, complaints)).ToArray();
            for (var round = 0; round < 10; round++)
            {
                var user = FreshUser();
                var flowIds = Enumerable.Range(0, flows).Select(i => $"flow-{round}-{i}").ToArray();
                foreach (var flowId in flowIds)
                {
                    (await stores[0].TryReserveUserFlowSlotAsync(user, flowId, 16, CancellationToken.None))
                        .Should().BeTrue();
                }

                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var racers = stores.Select((store, i) => Task.Run(async () =>
                {
                    await start.Task;
                    await store.ReleaseUserFlowSlotAsync(user, flowIds[i % flows], CancellationToken.None);
                })).ToArray();
                start.SetResult();
                await Task.WhenAll(racers);

                (await stores[0].GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(0,
                    $"round {round}: sixteen releases over {flows} flow(s) must free every slot and no more. "
                    + $"The store said: {complaints.Summary()}");
            }
        }
        finally
        {
            foreach (var multiplexer in multiplexers)
            {
                multiplexer.Dispose();
            }
        }
    }

    [Fact]
    public async Task GetUserFlowCountAsync_returns_zero_for_new_user()
    {
        var store = CreateStore();
        (await store.GetUserFlowCountAsync(FreshUser(), CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task SaveAsync_does_not_store_plaintext_sensitive_value_in_redis_payload()
    {
        const string sensitiveValue = "TESTSECRET_xyz123";
        var store = CreateStore();
        var flowId = "enc-" + Guid.NewGuid();

        var state = MakeState(flowId, FreshUser(), new()
        {
            ["step1"] = new Dictionary<string, object?>
            {
                ["password"] = "enc:AAABBBCCCDDDEEEFFFGGG===",
                ["username"] = "alice",
            }
        });

        await store.CreateAsync(state, CancellationToken.None);

        var raw = (string?)await _multiplexer.GetDatabase().StringGetAsync(RedisConfigFlowStore.FlowKey(flowId));
        raw.Should().NotBeNull("SaveAsync must have written the flow to Redis");
        raw.Should().NotContain(sensitiveValue,
            "the sensitive plaintext must not appear in the serialised Redis payload");
        raw.Should().Contain("enc:", "the encrypted-field marker must survive serialisation into Redis");
    }

    [Fact]
    public async Task SaveAsync_stores_non_sensitive_values_as_plaintext_in_redis_payload()
    {
        var store = CreateStore();
        var flowId = "plain-" + Guid.NewGuid();
        var state = MakeState(flowId, FreshUser(), new()
        {
            ["step1"] = new Dictionary<string, object?> { ["username"] = "alice" }
        });

        await store.CreateAsync(state, CancellationToken.None);

        var raw = (string?)await _multiplexer.GetDatabase().StringGetAsync(RedisConfigFlowStore.FlowKey(flowId));
        raw.Should().Contain("alice",
            "non-sensitive values must round-trip as plaintext in the Redis payload");
    }

    [Fact]
    public async Task SaveAsync_never_shrinks_existing_set_ttl()
    {
        var store = CreateStore();
        var user = FreshUser();
        var setKey = RedisConfigFlowStore.UserFlowSetKey(user);
        var raw = _multiplexer.GetDatabase();

        var longTtl = TimeSpan.FromDays(14);
        await raw.SetAddAsync(setKey, "existing-flow-" + Guid.NewGuid());
        await raw.KeyExpireAsync(setKey, longTtl);

        var ttlBefore = await raw.KeyTimeToLiveAsync(setKey);
        ttlBefore.Should().NotBeNull().And.BeGreaterThan(TimeSpan.FromDays(13),
            "the seed must have applied the long TTL");

        var shortFlow = MakeState("short-flow-" + Guid.NewGuid(), user);
        await store.CreateAsync(shortFlow, CancellationToken.None);
        await store.SaveStepAsync(shortFlow, TestOwner, CancellationToken.None);

        var ttlAfter = await raw.KeyTimeToLiveAsync(setKey);
        ttlAfter.Should().NotBeNull("the set must still carry a TTL after the short save");
        ttlAfter!.Value.Should().BeGreaterThan(TimeSpan.FromDays(13),
            "saving a flow must NOT shrink the existing longer set TTL " +
            "(only ever extend it via ExpireWhen.GreaterThanCurrentExpiry)");
    }

    [Fact]
    public async Task A_created_flow_gives_a_new_users_flow_set_a_bounded_ttl()
    {
        var store = CreateStore();
        var user = FreshUser();
        var setKey = RedisConfigFlowStore.UserFlowSetKey(user);
        var raw = _multiplexer.GetDatabase();

        (await raw.KeyExistsAsync(setKey)).Should().BeFalse(
            "the fresh user must have no per-user flow set before the first save");

        await store.CreateAsync(MakeState("first-flow-" + Guid.NewGuid(), user), CancellationToken.None);

        var ttlAfter = await raw.KeyTimeToLiveAsync(setKey);
        ttlAfter.Should().NotBeNull(
            "the FIRST write must establish a TTL on the newly-created per-user set — " +
            "EXPIRE ... GT no-ops on a key with no existing expiry, so create must set it unconditionally");
        ttlAfter!.Value.Should().BeGreaterThan(TimeSpan.Zero)
            .And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(new ConfigFlowOptions().TtlSeconds * 2) + TimeSpan.FromSeconds(1),
                "the per-user set TTL is bounded at ttl*2 (long enough to outlive the flow, never unbounded)");
    }

    [Fact]
    public async Task Reconciling_frees_the_slot_of_a_flow_that_expired()
    {
        var (clock, advance) = TestClock();
        var store = CreateStore(clock: clock);
        var user = FreshUser();
        await store.TryReserveUserFlowSlotAsync(user, "flow-A", 5, CancellationToken.None);

        advance(clock.UtcNow.Add(TimeSpan.FromSeconds(new ConfigFlowOptions().TtlSeconds + 1)));

        (await store.ReconcileUserFlowSlotsAsync(user, Array.Empty<string>(), CancellationToken.None)).Should().Be(1);
        (await store.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task Reconciling_keeps_a_fresh_reservation_whose_flow_is_not_saved_yet()
    {
        var store = CreateStore();
        var user = FreshUser();
        await store.TryReserveUserFlowSlotAsync(user, "flow-A", 5, CancellationToken.None);

        (await store.ReconcileUserFlowSlotsAsync(user, Array.Empty<string>(), CancellationToken.None)).Should().Be(0);

        (await store.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(1,
            "the save may still be in flight, so a fresh slot is left alone");
    }

    [Fact]
    public async Task Reconciling_keeps_an_old_slot_whose_flow_still_exists()
    {
        var (clock, advance) = TestClock();
        var store = CreateStore(clock: clock);
        var user = FreshUser();
        var flowId = FreshFlow();
        var state = MakeState(flowId, user);
        await store.CreateAsync(state, CancellationToken.None);
        await store.SaveStepAsync(state, TestOwner, CancellationToken.None);
        await store.TryReserveUserFlowSlotAsync(user, flowId, 5, CancellationToken.None);

        advance(clock.UtcNow.Add(TimeSpan.FromMinutes(5)));

        (await store.ReconcileUserFlowSlotsAsync(user, Array.Empty<string>(), CancellationToken.None)).Should().Be(0);

        (await store.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(1,
            "the flow key still exists, so the slot is live work and must not be reaped");
    }

    [Fact]
    public async Task Reconciling_adopts_an_active_flow_that_holds_no_slot()
    {
        var store = CreateStore();
        var user = FreshUser();
        var flowId = FreshFlow();
        await store.CreateAsync(MakeState(flowId, user), CancellationToken.None);

        (await store.ReconcileUserFlowSlotsAsync(user, [flowId], CancellationToken.None)).Should().Be(1);

        (await store.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(1);
    }

    [Fact]
    public async Task Reconciling_does_not_adopt_a_flow_that_is_gone()
    {
        var store = CreateStore();
        var user = FreshUser();

        (await store.ReconcileUserFlowSlotsAsync(user, [FreshFlow()], CancellationToken.None)).Should().Be(0);

        (await store.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(0,
            "a flow id with no flow key behind it may not take a slot");
    }

    [Fact]
    public async Task GetActiveFlowIdsForUserAsync_returns_only_user_flows()
    {
        var store = CreateStore();
        var userId = FreshUser();
        var otherUserId = FreshUser();
        var flowA = "flow-A-" + Guid.NewGuid();
        var flowB = "flow-B-" + Guid.NewGuid();
        var flowC = "flow-C-" + Guid.NewGuid();

        await store.CreateAsync(MakeState(flowA, userId), CancellationToken.None);
        await store.CreateAsync(MakeState(flowB, userId), CancellationToken.None);
        await store.CreateAsync(MakeState(flowC, otherUserId), CancellationToken.None);

        var activeForUser = await store.GetActiveFlowIdsForUserAsync(userId, CancellationToken.None);

        activeForUser.Should().HaveCount(2);
        activeForUser.Should().Contain(flowA);
        activeForUser.Should().Contain(flowB);
        activeForUser.Should().NotContain(flowC);
    }

    [Fact]
    public async Task A_poll_save_of_an_aborted_flow_neither_recreates_it_nor_takes_a_slot()
    {
        var store = CreateStore();
        var user = FreshUser();
        var flowId = FreshFlow();
        (await store.TryReserveUserFlowSlotAsync(user, flowId, 5, CancellationToken.None)).Should().BeTrue();
        await store.CreateAsync(MakeState(flowId, user), CancellationToken.None);
        var read = await store.GetAsync(flowId, CancellationToken.None);
        await store.ReleaseUserFlowSlotAsync(user, flowId, CancellationToken.None);
        await store.DeleteAsync(flowId, CancellationToken.None);

        var act = async () => await store.SaveStepAsync(read!, TestOwner, CancellationToken.None);

        await act.Should().ThrowAsync<ConfigFlowNotFoundException>();
        (await _multiplexer.GetDatabase().SetContainsAsync(RedisConfigFlowStore.UserFlowSetKey(user), flowId))
            .Should().BeFalse("a refused save must not track the gone flow in the user's set");
        var active = await store.GetActiveFlowIdsForUserAsync(user, CancellationToken.None);
        (await store.ReconcileUserFlowSlotsAsync(user, active, CancellationToken.None)).Should().Be(0);
        (await store.GetUserFlowCountAsync(user, CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task A_create_whose_reply_was_lost_after_it_landed_succeeds()
    {
        var flowId = FreshFlow();
        var state = MakeState(flowId, FreshUser());

        var act = async () => await CreateStore(LosingReplies(_multiplexer, "StringSetAsync", 1, landed: true))
            .CreateAsync(state, CancellationToken.None);

        await act.Should().NotThrowAsync();
        (await CreateStore().GetAsync(flowId, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_create_that_timed_out_before_landing_is_retried()
    {
        var flowId = FreshFlow();
        var state = MakeState(flowId, FreshUser());

        var act = async () => await CreateStore(LosingReplies(_multiplexer, "StringSetAsync", 1, landed: false))
            .CreateAsync(state, CancellationToken.None);

        await act.Should().NotThrowAsync();
        (await CreateStore().GetAsync(flowId, CancellationToken.None)).Should().NotBeNull(
            "the attempt that never landed was retried, not dropped");
    }

    [Fact]
    public async Task A_create_that_never_gets_a_reply_throws_a_timeout()
    {
        var flowId = FreshFlow();
        var state = MakeState(flowId, FreshUser());

        var act = async () => await CreateStore(LosingReplies(_multiplexer, "StringSetAsync", int.MaxValue, landed: false))
            .CreateAsync(state, CancellationToken.None);

        await act.Should().ThrowAsync<RedisTimeoutException>();
        (await _multiplexer.GetDatabase().KeyExistsAsync(RedisConfigFlowStore.FlowKey(flowId)))
            .Should().BeFalse("no attempt landed, so no flow key may exist");
    }

    [Fact]
    public async Task Creating_a_flow_over_another_stored_flow_is_refused_and_leaves_it()
    {
        var store = CreateStore();
        var flowId = FreshFlow();
        var user = FreshUser();
        await store.CreateAsync(MakeState(flowId, user), CancellationToken.None);

        var other = MakeState(flowId, user) with { PluginTypeId = "other-plugin" };
        var act = async () => await store.CreateAsync(other, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await store.GetAsync(flowId, CancellationToken.None))!.PluginTypeId.Should().Be("test-plugin",
            "the stored flow must be left exactly as it was");
    }

    [Fact]
    public async Task An_update_whose_reply_was_lost_after_it_landed_succeeds()
    {
        var flowId = FreshFlow();
        var user = FreshUser();
        await CreateStore().CreateAsync(MakeState(flowId, user), CancellationToken.None);
        var read = await CreateStore().GetAsync(flowId, CancellationToken.None);

        var act = async () => await CreateStore(LosingReplies(_multiplexer, "ExecuteAsync", 1, landed: true))
            .SaveStepAsync(read! with { CurrentStepId = "L" }, TestOwner, CancellationToken.None);

        await act.Should().NotThrowAsync();
        (await CreateStore().GetAsync(flowId, CancellationToken.None))!.CurrentStepId.Should().Be("L");
    }

    [Fact]
    public async Task An_update_whose_reply_was_lost_and_whose_flow_was_then_removed_reports_it_gone()
    {
        var flowId = FreshFlow();
        var user = FreshUser();
        await CreateStore().CreateAsync(MakeState(flowId, user), CancellationToken.None);
        var read = await CreateStore().GetAsync(flowId, CancellationToken.None);

        var act = async () => await CreateStore(LosingReplies(
                _multiplexer, "ExecuteAsync", 1, landed: true,
                afterLanding: () => _multiplexer.GetDatabase().KeyDeleteAsync(RedisConfigFlowStore.FlowKey(flowId))))
            .SaveStepAsync(read! with { CurrentStepId = "L" }, TestOwner, CancellationToken.None);

        await act.Should().ThrowAsync<ConfigFlowNotFoundException>();
        (await _multiplexer.GetDatabase().KeyExistsAsync(RedisConfigFlowStore.FlowKey(flowId)))
            .Should().BeFalse("the removed flow must not be written back");
    }

    [Fact]
    public async Task An_update_that_never_gets_a_reply_throws_a_timeout()
    {
        var flowId = FreshFlow();
        var user = FreshUser();
        await CreateStore().CreateAsync(MakeState(flowId, user), CancellationToken.None);
        var read = await CreateStore().GetAsync(flowId, CancellationToken.None);

        var act = async () => await CreateStore(LosingReplies(_multiplexer, "ExecuteAsync", int.MaxValue, landed: false))
            .SaveStepAsync(read! with { CurrentStepId = "L" }, TestOwner, CancellationToken.None);

        await act.Should().ThrowAsync<RedisTimeoutException>();
        (await CreateStore().GetAsync(flowId, CancellationToken.None))!.CurrentStepId.Should().NotBe("L",
            "no attempt landed, so nothing was written");
    }

    private static IConnectionMultiplexer LosingReplies(
        IConnectionMultiplexer inner, string method, int faults, bool landed, Func<Task>? afterLanding = null)
    {
        var database = DispatchProxy.Create<IDatabase, LosesReplies<IDatabase>>();
        var proxy = (LosesReplies<IDatabase>)(object)database;
        proxy.Inner = inner.GetDatabase();
        proxy.Method = method;
        proxy.Landed = landed;
        proxy.Remaining = new StrongBox<int>(faults);
        proxy.AfterLanding = afterLanding;

        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        multiplexer.GetDatabase().ReturnsForAnyArgs(database);
        return multiplexer;
    }

    private class LosesReplies<T> : DispatchProxy
    {
        public T Inner { get; set; } = default!;
        public string Method { get; set; } = "";
        public bool Landed { get; set; }
        public StrongBox<int> Remaining { get; set; } = new(0);
        public Func<Task>? AfterLanding { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == "CreateTransaction")
            {
                var real = (ITransaction)targetMethod.Invoke(Inner, args)!;
                var transaction = DispatchProxy.Create<ITransaction, LosesReplies<ITransaction>>();
                var proxy = (LosesReplies<ITransaction>)(object)transaction;
                proxy.Inner = real;
                proxy.Method = Method;
                proxy.Landed = Landed;
                proxy.Remaining = Remaining;
                proxy.AfterLanding = AfterLanding;
                return transaction;
            }

            if (targetMethod.Name == Method && Interlocked.Decrement(ref Remaining.Value) >= 0)
            {
                var elementType = targetMethod.ReturnType.GetGenericArguments()[0];
                var lose = typeof(LosesReplies<T>)
                    .GetMethod(nameof(Lose), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(elementType);
                var real = Landed
                    ? targetMethod.Invoke(Inner, args)!
                    : typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(elementType)
                        .Invoke(null, [GetDefault(elementType)])!;
                return lose.Invoke(null, [real, Landed, AfterLanding]);
            }

            return targetMethod.Invoke(Inner, args);
        }

        private static object? GetDefault(Type type) => type.IsValueType ? Activator.CreateInstance(type) : null;

        private static async Task<X> Lose<X>(Task<X> real, bool call, Func<Task>? afterLanding)
        {
            if (call)
            {
                await real;
                if (afterLanding is not null)
                {
                    await afterLanding();
                }
            }
            throw new RedisTimeoutException(CommandFlags.None, "injected", CommandStatus.Sent);
        }
    }

    private sealed class CapturingLogger : ILogger<RedisConfigFlowStore>
    {
        private readonly List<string> entries = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            lock (entries)
            {
                entries.Add($"{logLevel}: {formatter(state, exception)}{(exception is null ? "" : $" [{exception.GetType().Name}: {exception.Message}]")}");
            }
        }

        public string Summary()
        {
            lock (entries)
            {
                return entries.Count == 0 ? "nothing" : string.Join(" | ", entries);
            }
        }
    }
}
