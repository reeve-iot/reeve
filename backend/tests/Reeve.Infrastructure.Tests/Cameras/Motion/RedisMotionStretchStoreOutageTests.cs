using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Cameras.Motion;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class RedisMotionStretchStoreOutageTests
{
    private static readonly Guid Camera = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");

    private static (RedisMotionStretchStore Store, IConnectionMultiplexer Redis) Disconnected()
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.IsConnected.Returns(false);
        return (new RedisMotionStretchStore(redis), redis);
    }

    [Fact]
    public async Task Every_call_fails_at_once_while_the_multiplexer_is_disconnected()
    {
        var (store, redis) = Disconnected();
        var candidate = new MotionStretchRecord(Guid.NewGuid(), DateTimeOffset.UnixEpoch, MotionStretchMode.Counted);
        var now = DateTimeOffset.UtcNow;

        var calls = new Func<Task>[]
        {
            () => store.GetPtzWindowAsync(Camera, default),
            () => store.StartOrExtendAsync(Camera, candidate, default),
            () => store.ExtendDueAsync(Camera, candidate.StretchId, now, default),
            () => store.RecordPtzSignalAsync(Camera, now, now.AddSeconds(10), now, default),
        };

        foreach (var call in calls)
        {
            await call.Should().ThrowAsync<RedisConnectionException>();
        }

        redis.DidNotReceiveWithAnyArgs().GetDatabase();
    }
}
