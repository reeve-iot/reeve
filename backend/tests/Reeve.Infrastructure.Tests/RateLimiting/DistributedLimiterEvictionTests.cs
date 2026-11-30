using System.Threading.RateLimiting;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.RateLimiting;
using Reeve.Tests.Shared.Fakes;

namespace Reeve.Infrastructure.Tests.RateLimiting;

public sealed class DistributedLimiterEvictionTests
{
    [Fact]
    public async Task An_idle_partition_is_evicted_and_its_successor_still_sees_the_spent_budget()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 9, 26, 10, 0, 0, TimeSpan.Zero));
        var timeProvider = new FakeTimeProvider();
        var storage = new InMemoryRateLimitStorage(clock);
        var options = new RateLimitingStorageOptions { KeyPrefix = "ratelimit" };
        var created = 0;
        using var limiter = PartitionedRateLimiter.Create<string, string>(key =>
        {
            var partition = RateLimitingExtensions.GetDistributedFixedWindowPartition(
                storage, options, clock, timeProvider, "webhooks", key, permitLimit: 1, window: TimeSpan.FromHours(1));
            return RateLimitPartition.Get(partition.PartitionKey, k =>
            {
                Interlocked.Increment(ref created);
                return partition.Factory(k);
            });
        });

        using (var first = await limiter.AcquireAsync("hook-1"))
        {
            first.IsAcquired.Should().BeTrue();
        }

        RateLimitLease? later = null;
        for (var round = 0; round < 50 && Volatile.Read(ref created) < 2; round++)
        {
            timeProvider.Advance(TimeSpan.FromSeconds(11));
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            later?.Dispose();
            later = await limiter.AcquireAsync("hook-1");
        }

        using (later)
        {
            created.Should().Be(2, "the idle limiter was dropped and a new one built for the next request");
            later!.IsAcquired.Should().BeFalse("the window's count lives in the storage, not in the evicted limiter");
        }
    }

    [Fact]
    public async Task An_acquire_on_a_disposed_limiter_still_spends_the_storage_budget()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 9, 26, 10, 0, 0, TimeSpan.Zero));
        var timeProvider = new FakeTimeProvider();
        var storage = new InMemoryRateLimitStorage(clock);
        var options = new RateLimitingStorageOptions { KeyPrefix = "ratelimit" };
        var partition = RateLimitingExtensions.GetDistributedFixedWindowPartition(
            storage, options, clock, timeProvider, "webhooks", "hook-2", permitLimit: 1, window: TimeSpan.FromHours(1));
        var limiter = partition.Factory("hook-2");

        await limiter.DisposeAsync();

        using (var lease = await limiter.AcquireAsync())
        {
            lease.IsAcquired.Should().BeTrue(
                "a disposed instance must still forward to storage, or the one spent permit vanishes with it");
        }

        (await storage.TryAcquireAsync(partition.PartitionKey, permitLimit: 1, window: TimeSpan.FromHours(1)))
            .Allowed.Should().BeFalse("the acquire on the disposed limiter must have spent the permit in storage");
    }
}
