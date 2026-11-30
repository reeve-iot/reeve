using AwesomeAssertions;
using Reeve.Infrastructure.Cameras.Motion;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Cameras.Motion;

[Collection("RedisIntegration")]
public sealed class RedisCameraMotionReaderTests(RedisContainerFixture redisFixture)
{
    [Fact]
    public async Task A_stretch_the_store_started_reads_as_motion_only_when_counted()
    {
        using var connection = await redisFixture.ConnectAsync();
        var store = new RedisMotionStretchStore(connection);
        var counted = Guid.NewGuid();
        var masked = Guid.NewGuid();
        var quiet = Guid.NewGuid();
        var onset = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await store.StartOrExtendAsync(counted, new MotionStretchRecord(Guid.NewGuid(), onset, MotionStretchMode.Counted), default);
        await store.StartOrExtendAsync(masked, new MotionStretchRecord(Guid.NewGuid(), onset, MotionStretchMode.Masked), default);

        var result = await new RedisCameraMotionReader(connection).ReadCountedAsync([counted, masked, quiet], default);

        result.Should().BeEquivalentTo([counted]);
    }
}
