using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Application.BabyMonitor;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.IntegrationTests.BabyMonitor;

[Collection("RedisIntegration")]
public sealed class RedisBabyMonitorSessionStoreTests(RedisContainerFixture fixture)
{
    [Fact]
    public async Task Create_and_delete_remove_the_session_from_live_and_lapsed_lists()
    {
        using var redis = await fixture.ConnectAsync();
        var profile = Guid.NewGuid();
        var store = Create(redis);
        var id = await store.CreateAsync(profile, Guid.NewGuid(), "phone-a", default);

        (await store.ListAsync(profile, default)).Live.Should().ContainSingle(item => item.SessionId == id);
        await store.DeleteAsync(profile, id, default);
        var list = await store.ListAsync(profile, default);
        list.Live.Should().BeEmpty();
        list.Lapsed.Should().BeEmpty();
    }

    [Fact]
    public async Task An_expired_key_is_reported_as_lapsed()
    {
        using var redis = await fixture.ConnectAsync();
        var store = Create(redis, ttl: 3);
        var profile = Guid.NewGuid();
        var id = await store.CreateAsync(profile, Guid.NewGuid(), "phone-a", default);
        await Task.Delay(TimeSpan.FromSeconds(3.5));

        var list = await store.ListAsync(profile, default);
        list.Live.Should().BeEmpty();
        list.Lapsed.Should().ContainSingle(item => item.SessionId == id);
    }

    [Fact]
    public async Task Starting_again_for_the_same_installation_replaces_the_previous_session()
    {
        using var redis = await fixture.ConnectAsync();
        var store = Create(redis);
        var profile = Guid.NewGuid();
        var user = Guid.NewGuid();
        var first = await store.CreateAsync(profile, user, "phone-a", default);
        var second = await store.CreateAsync(profile, user, "phone-a", default);

        var list = await store.ListAsync(profile, default);
        list.Live.Should().ContainSingle(item => item.SessionId == second);
        list.Live.Should().NotContain(item => item.SessionId == first);
        list.Lapsed.Should().BeEmpty();
    }

    [Fact]
    public async Task Renewing_an_expired_session_does_not_resurrect_it()
    {
        using var redis = await fixture.ConnectAsync();
        var store = Create(redis, ttl: 3);
        var profile = Guid.NewGuid();
        var id = await store.CreateAsync(profile, Guid.NewGuid(), "phone-a", default);
        await Task.Delay(TimeSpan.FromSeconds(3.5));

        (await store.TryRenewAsync(profile, id, default)).Should().BeFalse();
        var list = await store.ListAsync(profile, default);
        list.Live.Should().BeEmpty();
        list.Lapsed.Should().ContainSingle(item => item.SessionId == id);
    }

    [Fact]
    public async Task Renewing_a_live_session_extends_its_key_and_index_leases()
    {
        using var redis = await fixture.ConnectAsync();
        var store = Create(redis, ttl: 3);
        var profile = Guid.NewGuid();
        var id = await store.CreateAsync(profile, Guid.NewGuid(), "phone-a", default);
        var db = redis.GetDatabase();
        var index = BabyMonitorRedisKeys.SessionIndex(profile);
        var indexTtlBefore = await db.KeyTimeToLiveAsync(index);
        indexTtlBefore.HasValue.Should().BeTrue();
        await Task.Delay(TimeSpan.FromSeconds(2));

        (await store.TryRenewAsync(profile, id, default)).Should().BeTrue();
        var indexTtlAfter = await db.KeyTimeToLiveAsync(index);
        indexTtlAfter.Should().NotBeNull();
        indexTtlAfter.HasValue.Should().BeTrue();
        indexTtlAfter.GetValueOrDefault().Should().BeGreaterThan(TimeSpan.FromSeconds(5));
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        (await store.ListAsync(profile, default)).Live.Should().ContainSingle(item => item.SessionId == id);
    }

    [Fact]
    public async Task The_session_limit_ignores_lapsed_and_malformed_index_entries()
    {
        using var redis = await fixture.ConnectAsync();
        var store = Create(redis, ttl: 3, max: 1);
        var profile = Guid.NewGuid();
        var expiredId = await store.CreateAsync(profile, Guid.NewGuid(), "old-phone", default);
        var db = redis.GetDatabase();
        await db.HashSetAsync(BabyMonitorRedisKeys.SessionIndex(profile), "not-a-guid", "bad-json");
        await Task.Delay(TimeSpan.FromSeconds(3.5));

        var next = await store.CreateAsync(profile, Guid.NewGuid(), "new-phone", default);

        var list = await store.ListAsync(profile, default);
        list.Live.Should().ContainSingle(item => item.SessionId == next);
        list.Lapsed.Should().ContainSingle(item => item.SessionId == expiredId);
    }

    [Fact]
    public async Task Concurrent_starts_cannot_both_exceed_the_profile_limit()
    {
        using var firstRedis = await fixture.ConnectAsync();
        using var secondRedis = await fixture.ConnectAsync();
        var profile = Guid.NewGuid();
        var first = Create(firstRedis, max: 1);
        var second = Create(secondRedis, max: 1);

        var outcomes = await Task.WhenAll(Attempt(first, profile, "phone-a"), Attempt(second, profile, "phone-b"));

        outcomes.Count(value => value).Should().Be(1);
    }

    [Fact]
    public async Task Session_and_index_expirations_are_bounded_by_the_configured_lease()
    {
        using var redis = await fixture.ConnectAsync();
        var store = Create(redis, ttl: 10);
        var profile = Guid.NewGuid();
        var id = await store.CreateAsync(profile, Guid.NewGuid(), "phone-a", default);
        var db = redis.GetDatabase();

        (await db.KeyTimeToLiveAsync(BabyMonitorRedisKeys.Session(profile, id))).Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(10));
        (await db.KeyTimeToLiveAsync(BabyMonitorRedisKeys.SessionIndex(profile))).Should().BeGreaterThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task The_configured_profile_limit_is_enforced()
    {
        using var redis = await fixture.ConnectAsync();
        var store = Create(redis, max: 1);
        var profile = Guid.NewGuid();
        await store.CreateAsync(profile, Guid.NewGuid(), "phone-a", default);

        var act = () => store.CreateAsync(profile, Guid.NewGuid(), "phone-b", default);
        await act.Should().ThrowAsync<BabyMonitorSessionLimitException>();
    }

    [Fact]
    public async Task A_delete_racing_a_listing_from_another_connection_is_never_reported_as_lapsed()
    {
        using var writer = await fixture.ConnectAsync();
        using var reader = await fixture.ConnectAsync();
        var deleting = Create(writer);
        var listing = Create(reader);
        var profile = Guid.NewGuid();
        var user = Guid.NewGuid();

        for (var iteration = 0; iteration < 200; iteration++)
        {
            var id = await deleting.CreateAsync(profile, user, $"phone-{iteration}", default);
            using var gate = new ManualResetEventSlim();
            var delete = Task.Run(() => { gate.Wait(); return deleting.DeleteAsync(profile, id, default); });
            var list = Task.Run(() => { gate.Wait(); return listing.ListAsync(profile, default); });
            gate.Set();
            await delete;

            (await list).Lapsed.Should().BeEmpty($"iteration {iteration} deleted the session instead of letting it expire");
        }
    }

    [Fact]
    public async Task An_expired_session_stays_lapsed_for_every_listing_until_a_commit_removes_its_index_field()
    {
        using var redis = await fixture.ConnectAsync();
        var store = Create(redis, ttl: 3);
        var profile = Guid.NewGuid();
        var id = await store.CreateAsync(profile, Guid.NewGuid(), "phone-a", default);
        await Task.Delay(TimeSpan.FromSeconds(3.5));

        (await store.ListAsync(profile, default)).Lapsed.Should().ContainSingle(item => item.SessionId == id);
        (await store.ListAsync(profile, default)).Lapsed.Should().ContainSingle(item => item.SessionId == id);
        var rules = new BabyMonitorRules(profile, 1, Guid.NewGuid(), new HashSet<string>(), 1, TimeSpan.Zero, 0, false, TimeSpan.Zero, TimeSpan.FromMinutes(1), null);
        var next = new BabyMonitorStoredState(1, BabyMonitorMachineState.Initial(rules), "0-0", [], Guid.NewGuid());
        var committed = await new RedisBabyMonitorStateStore(redis, TimeProvider.System).TryCommitAsync(profile, null, next, TimeSpan.FromMinutes(2), [id], default);

        committed.Should().Be(BabyMonitorCommitOutcome.Committed);
        var after = await store.ListAsync(profile, default);
        after.Lapsed.Should().BeEmpty();
        after.Live.Should().BeEmpty();
    }

    private static RedisBabyMonitorSessionStore Create(StackExchange.Redis.IConnectionMultiplexer redis, int ttl = 90, int max = 16)
        => new(redis, Options.Create(new BabyMonitorOptions { SessionTtlSeconds = ttl, MaxSessionsPerProfile = max }));

    private static async Task<bool> Attempt(RedisBabyMonitorSessionStore store, Guid profile, string installation)
    {
        try
        {
            await store.CreateAsync(profile, Guid.NewGuid(), installation, default);
            return true;
        }
        catch (BabyMonitorSessionLimitException)
        {
            return false;
        }
    }
}
