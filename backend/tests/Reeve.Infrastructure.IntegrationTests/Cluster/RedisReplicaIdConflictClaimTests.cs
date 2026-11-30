using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Mqtt;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Cluster;

[Collection("RedisIntegration")]
public sealed class RedisReplicaIdConflictClaimTests(RedisContainerFixture redisFixture) : IAsyncLifetime
{
    private IConnectionMultiplexer redis = null!;

    public async ValueTask InitializeAsync()
    {
        redis = await redisFixture.ConnectAsync();
        await redis.GetDatabase().KeyDeleteAsync(ReplicaIdConflictReporter.Key("claim-test"));
    }

    public ValueTask DisposeAsync()
    {
        redis.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Two_process_claims_for_one_replica_id_share_a_redis_hash_with_the_membership_ttl()
    {
        var options = Options.Create(new CoordinationOptions { Clustered = true, PeerGrace = TimeSpan.FromSeconds(45) });
        var time = new ManualTimeProvider();
        var first = Reporter(options, time);
        var second = Reporter(options, time);
        var database = redis.GetDatabase();
        var key = ReplicaIdConflictReporter.Key("claim-test");
        await database.HashSetAsync(key, "stale", DateTimeOffset.UtcNow.Subtract(TimeSpan.FromSeconds(136)).ToUnixTimeMilliseconds());

        await first.CheckAsync(CancellationToken.None);
        await second.CheckAsync(CancellationToken.None);

        (await database.HashLengthAsync(key)).Should().Be(3);
        time.Advance(TimeSpan.FromSeconds(136));
        await first.CheckAsync(CancellationToken.None);

        (await database.HashLengthAsync(key)).Should().Be(2);
        (await database.HashExistsAsync(key, "stale")).Should().BeFalse();
        var ttl = await database.KeyTimeToLiveAsync(key);
        ttl.Should().NotBeNull();
        ttl!.Value.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(options.Value.PeerGrace);

        await first.StopAsync(CancellationToken.None);
        (await database.HashLengthAsync(key)).Should().Be(1);
    }

    [Fact]
    public async Task A_claim_is_pruned_only_after_three_peer_graces_without_an_observed_change()
    {
        var options = Options.Create(new CoordinationOptions { Clustered = true, PeerGrace = TimeSpan.FromSeconds(45) });
        var time = new ManualTimeProvider();
        var reporter = Reporter(options, time);
        var database = redis.GetDatabase();
        var key = ReplicaIdConflictReporter.Key("claim-test");
        await database.HashSetAsync(key, "twin", 5);

        await reporter.CheckAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(134));
        await reporter.CheckAsync(CancellationToken.None);

        (await database.HashExistsAsync(key, "twin")).Should().BeTrue();
        time.Advance(TimeSpan.FromSeconds(1));
        await reporter.CheckAsync(CancellationToken.None);

        (await database.HashExistsAsync(key, "twin")).Should().BeFalse();
    }

    private ReplicaIdConflictReporter Reporter(IOptions<CoordinationOptions> options, TimeProvider timeProvider)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("claim-test");
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        return new ReplicaIdConflictReporter(redis, identity, Substitute.For<IAlertRegistry>(), clock, options, timeProvider,
            NullLogger<ReplicaIdConflictReporter>.Instance);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => timestamp;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(timestamp);
        public void Advance(TimeSpan duration) => timestamp += duration.Ticks;
    }
}
