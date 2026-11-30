using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Widgets;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Widgets;

[Collection("RedisIntegration")]
public sealed class RedisWidgetPreviewSessionServiceTests : IAsyncLifetime
{
    private readonly RedisContainerFixture _redisFixture;
    private IConnectionMultiplexer _multiplexer = null!;

    public RedisWidgetPreviewSessionServiceTests(RedisContainerFixture redisFixture)
    {
        _redisFixture = redisFixture;
    }

    public async ValueTask InitializeAsync() => _multiplexer = await _redisFixture.ConnectAsync();

    public ValueTask DisposeAsync()
    {
        _multiplexer.Dispose();
        return ValueTask.CompletedTask;
    }

    private RedisWidgetPreviewSessionService CreateService(
        int ttlMinutes = 15,
        int maxPerUser = 5,
        ISystemClock? clock = null,
        IConnectionMultiplexer? multiplexer = null) =>
        new(multiplexer ?? _multiplexer,
            Options.Create(new WidgetGalleryOptions
            {
                GalleryPageSize = 30,
                PreviewSessionTtlMinutes = ttlMinutes,
                MaxPreviewSessionsPerUser = maxPerUser,
            }),
            NullLogger<RedisWidgetPreviewSessionService>.Instance,
            clock ?? new Reeve.Infrastructure.Authentication.SystemClock());

    [Fact]
    public async Task Session_created_on_one_replica_is_resolvable_on_a_peer()
    {
        var replicaA = CreateService();
        var replicaB = CreateService();
        var userId = Guid.NewGuid();
        var repoId = Guid.NewGuid();

        var created = await replicaA.CreateAsync(userId, repoId, "energy-flow");

        var resolved = await replicaB.GetAsync(created.SessionId);

        resolved.Should().NotBeNull("the runtime iframe request may land on a different pod than the one that created the session");
        resolved!.SessionId.Should().Be(created.SessionId);
        resolved.UserId.Should().Be(userId);
        resolved.RepositoryId.Should().Be(repoId);
        resolved.WidgetId.Should().Be("energy-flow");
    }

    [Fact]
    public async Task Session_ended_on_one_replica_is_gone_on_a_peer()
    {
        var replicaA = CreateService();
        var replicaB = CreateService();

        var created = await replicaA.CreateAsync(Guid.NewGuid(), Guid.NewGuid(), "widget-a");
        await replicaB.EndAsync(created.SessionId);

        (await replicaA.GetAsync(created.SessionId)).Should().BeNull();
    }

    [Fact]
    public async Task GetAsync_returns_null_for_unknown_session()
    {
        var service = CreateService();

        (await service.GetAsync(Guid.NewGuid())).Should().BeNull();
    }

    [Fact]
    public async Task EndAsync_on_unknown_session_does_not_throw()
    {
        var service = CreateService();

        var act = async () => await service.EndAsync(Guid.NewGuid());

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task CreateAsync_evicts_oldest_when_at_MaxPreviewSessionsPerUser_cap()
    {
        var service = CreateService(maxPerUser: 3);
        var userId = Guid.NewGuid();
        var repoId = Guid.NewGuid();

        var s1 = await service.CreateAsync(userId, repoId, "w1");
        var s2 = await service.CreateAsync(userId, repoId, "w2");
        var s3 = await service.CreateAsync(userId, repoId, "w3");

        (await service.GetAsync(s1.SessionId)).Should().NotBeNull();

        var s4 = await service.CreateAsync(userId, repoId, "w4");

        (await service.GetAsync(s1.SessionId)).Should().BeNull("oldest session should have been evicted at the cap");
        (await service.GetAsync(s2.SessionId)).Should().NotBeNull();
        (await service.GetAsync(s3.SessionId)).Should().NotBeNull();
        (await service.GetAsync(s4.SessionId)).Should().NotBeNull();
    }

    [Fact]
    public async Task MaxPreviewSessionsPerUser_cap_is_per_user_not_global()
    {
        var service = CreateService(maxPerUser: 2);
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();
        var repoId = Guid.NewGuid();

        var a1 = await service.CreateAsync(userA, repoId, "w1");
        _ = await service.CreateAsync(userA, repoId, "w2");
        var b1 = await service.CreateAsync(userB, repoId, "w1");
        var b2 = await service.CreateAsync(userB, repoId, "w2");

        _ = await service.CreateAsync(userA, repoId, "w3");

        (await service.GetAsync(a1.SessionId)).Should().BeNull("userA is over the cap");
        (await service.GetAsync(b1.SessionId)).Should().NotBeNull("userB's sessions must not be affected");
        (await service.GetAsync(b2.SessionId)).Should().NotBeNull("userB's sessions must not be affected");
    }

    [Fact]
    public async Task GetAsync_returns_null_once_the_injected_clock_passes_the_expiry()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-04-28T10:00:00Z"));
        var service = CreateService(ttlMinutes: 15, clock: clock);

        var created = await service.CreateAsync(Guid.NewGuid(), Guid.NewGuid(), "widget-a");
        (await service.GetAsync(created.SessionId)).Should().NotBeNull();

        clock.Now = clock.Now.AddMinutes(16);

        (await service.GetAsync(created.SessionId)).Should().BeNull("the injected clock — not the Redis TTL — is the authority on session lifetime");
    }

    [Fact]
    public async Task CreateAsync_stamps_created_and_expiry_from_the_injected_clock()
    {
        var start = DateTimeOffset.Parse("2026-04-28T10:00:00Z");
        var service = CreateService(ttlMinutes: 15, clock: new MutableClock(start));

        var created = await service.CreateAsync(Guid.NewGuid(), Guid.NewGuid(), "widget-a");

        created.CreatedUtc.Should().Be(start);
        created.ExpiresUtc.Should().Be(start.AddMinutes(15));
    }

    [Fact]
    public async Task CreateAsync_evicts_in_creation_order_when_every_session_shares_one_clock_tick()
    {
        const int cap = 3;
        var service = CreateService(maxPerUser: cap, clock: new MutableClock(DateTimeOffset.Parse("2026-04-28T10:00:00Z")));
        var userId = Guid.NewGuid();
        var repoId = Guid.NewGuid();

        var created = new List<Guid>();
        for (var round = 0; round < 10; round++)
        {
            created.Add((await service.CreateAsync(userId, repoId, $"w{round}")).SessionId);

            for (var i = 0; i < created.Count; i++)
            {
                var alive = await service.GetAsync(created[i]) is not null;
                alive.Should().Be(
                    i >= created.Count - cap,
                    $"after {created.Count} creates only the last {cap} survive, and session #{i} must not be picked by its random GUID");
            }
        }
    }

    [Fact]
    public async Task CreateAsync_scores_the_user_index_strictly_above_every_earlier_session()
    {
        var service = CreateService(maxPerUser: 20, clock: new MutableClock(DateTimeOffset.Parse("2026-04-28T10:00:00Z")));
        var userId = Guid.NewGuid();
        var repoId = Guid.NewGuid();

        var created = new List<string>();
        for (var round = 0; round < 6; round++)
            created.Add((await service.CreateAsync(userId, repoId, $"w{round}")).SessionId.ToString("D"));

        var index = await _multiplexer.GetDatabase()
            .SortedSetRangeByRankWithScoresAsync(RedisWidgetPreviewSessionService.UserIndexKey(userId));

        index.Select(entry => (string)entry.Element!).Should()
            .Equal(created, "rank order decides eviction, so it must follow creation order");
        index.Select(entry => entry.Score).Should()
            .OnlyHaveUniqueItems("Redis breaks an equal-score tie by lexicographic member order, which is a random GUID here");
    }

    [Fact]
    public async Task A_fresh_sequence_outranks_members_scored_by_the_clock()
    {
        var clock = new MutableClock(DateTimeOffset.Parse("2026-04-28T10:00:00Z"));
        var service = CreateService(maxPerUser: 20, clock: clock);
        var userId = Guid.NewGuid();
        var indexKey = RedisWidgetPreviewSessionService.UserIndexKey(userId);
        var db = _multiplexer.GetDatabase();
        var earlier = Guid.NewGuid().ToString("D");

        await db.SortedSetAddAsync(indexKey, earlier, clock.UtcNow.ToUnixTimeMilliseconds());
        await db.KeyDeleteAsync(RedisWidgetPreviewSessionService.SequenceKey);

        var created = await service.CreateAsync(userId, Guid.NewGuid(), "w");

        var index = await db.SortedSetRangeByRankAsync(indexKey);
        index.Select(member => (string)member!).Should().Equal(
            [earlier, created.SessionId.ToString("D")],
            "a counter restarting at 1 would rank the new session below the older one and evict it first");
    }

    [Fact]
    public async Task Creates_on_separate_replicas_never_share_a_score()
    {
        var multiplexers = new List<IConnectionMultiplexer>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                multiplexers.Add(await _redisFixture.ConnectAsync());
            }

            var replicas = multiplexers.Select(m => CreateService(maxPerUser: 200, multiplexer: m)).ToArray();
            var userId = Guid.NewGuid();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var creates = Enumerable.Range(0, 100).Select(i => Task.Run(async () =>
            {
                await start.Task;
                await replicas[i % replicas.Length].CreateAsync(userId, Guid.NewGuid(), $"w{i}");
            })).ToArray();
            start.SetResult();
            await Task.WhenAll(creates);

            var index = await _multiplexer.GetDatabase()
                .SortedSetRangeByRankWithScoresAsync(RedisWidgetPreviewSessionService.UserIndexKey(userId));
            index.Should().HaveCount(100);
            index.Select(entry => entry.Score).Should().OnlyHaveUniqueItems(
                "a tie is broken by the random session id, so eviction would stop following creation order");
        }
        finally
        {
            foreach (var multiplexer in multiplexers)
            {
                multiplexer.Dispose();
            }
        }
    }

    private sealed class MutableClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset Now { get; set; } = now;

        public DateTimeOffset UtcNow => Now;
    }
}
