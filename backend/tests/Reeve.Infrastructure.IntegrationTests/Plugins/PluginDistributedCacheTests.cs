using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginDistributedCacheTests : IAsyncDisposable
{
    private static readonly Guid Instance = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    private readonly ReeveDbContext db = TestDbContextFactory.Create(nameof(PluginDistributedCacheTests));
    private readonly FakeTimeProvider time = new();
    private readonly PluginCacheExpiry expiry;
    private readonly ServiceProvider services;
    private readonly PluginDistributedCache cache;

    public PluginDistributedCacheTests()
    {
        services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseNpgsql(db.Database.GetConnectionString()).UseTimescaleDb())
            .BuildServiceProvider();
        expiry = new PluginCacheExpiry(time);
        cache = CacheOf(Instance);
    }

    public async ValueTask DisposeAsync()
    {
        await services.DisposeAsync();
        await db.DisposeAsync();
    }

    private PluginDistributedCache CacheOf(Guid instanceId) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), expiry, instanceId);

    private Task<int> ExpireAsync(string key) => db.PluginCacheEntries
        .Where(entry => entry.Key == key)
        .ExecuteUpdateAsync(set => set.SetProperty(entry => entry.ExpiresAtUtc, _ => DateTimeOffset.UtcNow));

    private Task<List<string>> StoredKeysAsync() =>
        db.PluginCacheEntries.AsNoTracking().OrderBy(entry => entry.Key).Select(entry => entry.Key).ToListAsync();

    private async Task<TimeSpan> RemainingAsync(string key) => (await db.Database
        .SqlQuery<TimeSpan>($"SELECT expires_at_utc - now() AS \"Value\" FROM integration.plugin_cache_entries WHERE key = {key}")
        .ToListAsync()).Single();

    [Fact]
    public async Task A_stored_value_is_read_back_and_a_second_set_replaces_it()
    {
        await cache.SetAsync("k", "first", TimeSpan.FromMinutes(5), CancellationToken.None);
        await cache.SetAsync("k", "second", TimeSpan.FromMinutes(5), CancellationToken.None);

        (await cache.GetAsync("k", CancellationToken.None)).Should().Be("second");
        (await cache.GetAsync("missing", CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(365 * 24 * 3600)]
    public async Task An_entry_without_a_usable_time_to_live_expires_at_the_maximum(int? ttlSeconds)
    {
        TimeSpan? ttl = ttlSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;

        await cache.SetAsync("set", "v", ttl, CancellationToken.None);
        await cache.TrySetAsync("try-set", "v", ttl, CancellationToken.None);

        (await RemainingAsync("set")).Should().BeGreaterThan(TimeSpan.FromDays(29)).And.BeLessThanOrEqualTo(TimeSpan.FromDays(30));
        (await RemainingAsync("try-set")).Should().BeGreaterThan(TimeSpan.FromDays(29)).And.BeLessThanOrEqualTo(TimeSpan.FromDays(30));
    }

    [Fact]
    public async Task A_time_to_live_below_the_maximum_is_kept()
    {
        await cache.SetAsync("k", "v", TimeSpan.FromHours(5), CancellationToken.None);

        (await RemainingAsync("k")).Should().BeGreaterThan(TimeSpan.FromHours(4)).And.BeLessThanOrEqualTo(TimeSpan.FromHours(5));
    }

    [Fact]
    public async Task An_expired_entry_counts_as_absent()
    {
        await cache.SetAsync("read", "old", null, CancellationToken.None);
        await cache.SetAsync("taken", "old", null, CancellationToken.None);
        await cache.SetAsync("claimed", "old", null, CancellationToken.None);
        await ExpireAsync("read");
        await ExpireAsync("taken");
        await ExpireAsync("claimed");

        (await cache.GetAsync("read", CancellationToken.None)).Should().BeNull();
        (await cache.GetDeleteAsync("taken", CancellationToken.None)).Should().BeNull();
        (await cache.TrySetAsync("claimed", "new", null, CancellationToken.None)).Should().BeTrue();
        (await cache.GetAsync("claimed", CancellationToken.None)).Should().Be("new");
    }

    [Fact]
    public async Task Try_set_leaves_a_live_value_alone_and_reports_that_it_lost()
    {
        await cache.SetAsync("k", "first", null, CancellationToken.None);

        (await cache.TrySetAsync("k", "second", null, CancellationToken.None)).Should().BeFalse();
        (await cache.GetAsync("k", CancellationToken.None)).Should().Be("first");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_try_sets_have_one_winner_whose_value_stays(bool overAnExpiredEntry)
    {
        if (overAnExpiredEntry)
        {
            await cache.SetAsync("k", "old", null, CancellationToken.None);
            await ExpireAsync("k");
        }

        var values = Enumerable.Range(0, 8).Select(index => $"caller-{index}").ToArray();
        var won = await Task.WhenAll(values.Select(value => cache.TrySetAsync("k", value, null, CancellationToken.None)));

        won.Count(outcome => outcome).Should().Be(1);
        (await cache.GetAsync("k", CancellationToken.None)).Should().Be(values[Array.IndexOf(won, true)]);
    }

    [Fact]
    public async Task Concurrent_get_deletes_hand_the_value_to_one_caller()
    {
        await cache.SetAsync("k", "once", null, CancellationToken.None);

        var taken = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => cache.GetDeleteAsync("k", CancellationToken.None)));

        taken.Where(value => value is not null).Should().Equal("once");
        (await cache.GetAsync("k", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_removed_key_is_gone_and_removing_an_absent_one_is_no_error()
    {
        await cache.SetAsync("k", "v", null, CancellationToken.None);

        await cache.RemoveAsync("k", CancellationToken.None);
        await cache.RemoveAsync("k", CancellationToken.None);

        (await cache.GetAsync("k", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Two_instances_never_see_or_touch_each_others_entries()
    {
        var other = CacheOf(Other);
        await cache.SetAsync("shared", "mine", null, CancellationToken.None);

        (await other.GetAsync("shared", CancellationToken.None)).Should().BeNull();
        (await other.GetDeleteAsync("shared", CancellationToken.None)).Should().BeNull();
        (await other.TrySetAsync("shared", "theirs", null, CancellationToken.None)).Should().BeTrue();
        await other.RemoveAsync("shared", CancellationToken.None);

        (await cache.GetAsync("shared", CancellationToken.None)).Should().Be("mine");
    }

    [Fact]
    public async Task A_write_removes_the_expired_entries_of_every_instance_once_a_minute()
    {
        await CacheOf(Other).SetAsync("expired-elsewhere", "v", null, CancellationToken.None);
        await cache.SetAsync("expired-here", "v", null, CancellationToken.None);
        await cache.SetAsync("live", "v", null, CancellationToken.None);
        await ExpireAsync("expired-elsewhere");
        await ExpireAsync("expired-here");

        await cache.SetAsync("within-the-minute", "v", null, CancellationToken.None);
        (await StoredKeysAsync()).Should().Equal("expired-elsewhere", "expired-here", "live", "within-the-minute");

        time.Advance(PluginCacheExpiry.Interval);
        await cache.TrySetAsync("after-the-minute", "v", null, CancellationToken.None);
        (await StoredKeysAsync()).Should().Equal("after-the-minute", "live", "within-the-minute");
    }

    [Fact]
    public async Task A_backlog_larger_than_one_batch_is_removed_by_the_writes_that_follow()
    {
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO integration.plugin_cache_entries (instance_id, key, value, expires_at_utc)
            SELECT {Instance}, 'expired-' || n, 'v', now() FROM generate_series(1, {PluginCacheExpiry.BatchSize + 1}) n
            """);

        await cache.SetAsync("first", "v", null, CancellationToken.None);
        await cache.SetAsync("second", "v", null, CancellationToken.None);

        (await StoredKeysAsync()).Should().Equal("first", "second");
    }

    [Fact]
    public async Task The_table_is_unlogged()
    {
        var persistence = await db.Database.SqlQuery<char>($"""
            SELECT relpersistence AS "Value" FROM pg_class WHERE oid = 'integration.plugin_cache_entries'::regclass
            """).ToListAsync();

        persistence.Should().Equal('u');
    }
}
