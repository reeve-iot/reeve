using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Cluster;

[Collection("RedisIntegration")]
public sealed class RedisClusterBusIntegrationTests(RedisContainerFixture redisFixture)
{
    [Fact]
    public async Task Counted_publish_returns_only_receivers_on_other_buses()
    {
        var redisA = await redisFixture.ConnectAsync();
        var redisB = await redisFixture.ConnectAsync();
        using var busA = new RedisClusterBus(
            redisA, new StubReplicaIdentity("count-a"), TestDomainMetrics.Create(), NullLogger<RedisClusterBus>.Instance);
        using var busB = new RedisClusterBus(
            redisB, new StubReplicaIdentity("count-b"), TestDomainMetrics.Create(), NullLogger<RedisClusterBus>.Instance);
        var channel = $"cluster:counted-publish:{Guid.NewGuid():N}";
        using var subscriptionA = busA.Subscribe<ClusterSignal>(channel, (_, _) => Task.CompletedTask);

        (await busA.PublishCountedAsync(channel, new ClusterSignal())).Should().Be(0);
        using var secondHandlerA = busA.Subscribe<ClusterSignal>(channel, (_, _) => Task.CompletedTask);
        (await busA.PublishCountedAsync(channel, new ClusterSignal())).Should().Be(0);

        using var subscriptionB = busB.Subscribe<ClusterSignal>(channel, (_, _) => Task.CompletedTask);
        (await busA.PublishCountedAsync(channel, new ClusterSignal())).Should().Be(1);
    }
}
