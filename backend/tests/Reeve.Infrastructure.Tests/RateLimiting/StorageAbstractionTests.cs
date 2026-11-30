using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.RateLimiting;
using Reeve.Tests.Shared.Fakes;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.RateLimiting;

public sealed class StorageAbstractionTests
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    [Fact]
    public void GetDistributedFixedWindowPartition_emits_policy_scoped_keys()
    {
        var options = new RateLimitingStorageOptions { KeyPrefix = "ratelimit" };
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var storage = new InMemoryRateLimitStorage(clock);
        var timeProvider = new FakeTimeProvider();

        var patPartition = RateLimitingExtensions.GetDistributedFixedWindowPartition(
            storage, options, clock, timeProvider, "pat-create", "user-x", permitLimit: 5, window: Window);
        var scanPartition = RateLimitingExtensions.GetDistributedFixedWindowPartition(
            storage, options, clock, timeProvider, "discovery-scan", "user-x", permitLimit: 5, window: Window);

        patPartition.PartitionKey.Should().Be("ratelimit:pat-create:user-x");
        scanPartition.PartitionKey.Should().Be("ratelimit:discovery-scan:user-x");
        patPartition.PartitionKey.Should().NotBe(scanPartition.PartitionKey,
            "the two policies must occupy distinct partitions");
    }

    [Fact]
    public void AddDistributedRateLimitStorage_counts_through_Redis_with_no_setting()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddDistributedRateLimitStorage();

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IRateLimitStorage>().Should().BeOfType<RedisRateLimitStorage>();
    }
}
