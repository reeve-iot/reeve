using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Cameras.Motion;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class RedisCameraMotionReaderTests
{
    private static readonly Guid Counted = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000c");
    private static readonly Guid Masked = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000d");
    private static readonly Guid Absent = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000e");
    private static readonly Guid Foreign = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000f");

    private static MotionStretchRecord Stretch(MotionStretchMode mode) => new(Guid.NewGuid(), DateTimeOffset.UnixEpoch, mode);

    private static (RedisCameraMotionReader Reader, IConnectionMultiplexer Redis) Connected(IDictionary<Guid, string> keys)
    {
        var database = Substitute.For<IDatabase>();
        database.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(call =>
            {
                var key = (string)call.Arg<RedisKey>()!;
                var match = keys.FirstOrDefault(entry => MotionKeys.Run(entry.Key) == key);
                return Task.FromResult(match.Value is null ? RedisValue.Null : (RedisValue)match.Value);
            });
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.IsConnected.Returns(true);
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(database);
        return (new RedisCameraMotionReader(redis), redis);
    }

    [Fact]
    public async Task Only_a_counted_stretch_is_motion()
    {
        var (reader, _) = Connected(new Dictionary<Guid, string>
        {
            [Counted] = Stretch(MotionStretchMode.Counted).Encode(),
            [Masked] = Stretch(MotionStretchMode.Masked).Encode(),
            [Foreign] = "not-a-stretch",
        });

        var result = await reader.ReadCountedAsync([Counted, Masked, Absent, Foreign], default);

        result.Should().BeEquivalentTo([Counted], "a masked stretch, a missing key and a value the gate did not write are all no motion");
    }

    [Fact]
    public async Task No_cameras_ask_redis_nothing()
    {
        var (reader, redis) = Connected(new Dictionary<Guid, string>());

        (await reader.ReadCountedAsync([], default)).Should().BeEmpty();

        redis.DidNotReceiveWithAnyArgs().GetDatabase();
    }

    [Fact]
    public async Task A_disconnected_multiplexer_fails_at_once()
    {
        var redis = Substitute.For<IConnectionMultiplexer>();
        redis.IsConnected.Returns(false);

        var read = () => new RedisCameraMotionReader(redis).ReadCountedAsync([Counted], default);

        await read.Should().ThrowAsync<RedisConnectionException>();
    }
}
