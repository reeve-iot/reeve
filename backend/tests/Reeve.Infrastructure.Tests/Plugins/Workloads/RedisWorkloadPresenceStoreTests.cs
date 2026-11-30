using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class RedisWorkloadPresenceStoreTests
{
    [Fact]
    public async Task Construction_defers_multiplexer_resolution_until_the_first_presence_read()
    {
        var database = Substitute.For<IDatabase>();
        database.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult(RedisValue.Null));
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(database);
        var wasResolved = false;
        var lazyMultiplexer = new Lazy<IConnectionMultiplexer>(() =>
        {
            wasResolved = true;
            return multiplexer;
        });

        var store = new RedisWorkloadPresenceStore(lazyMultiplexer, NullLogger<RedisWorkloadPresenceStore>.Instance);

        wasResolved.Should().BeFalse();
        (await store.TryGetAsync(Guid.NewGuid())).Should().BeNull();
        wasResolved.Should().BeTrue();
        multiplexer.Received(1).GetDatabase(Arg.Any<int>(), Arg.Any<object>());
    }
}
