using AwesomeAssertions;
using Reeve.Infrastructure.BabyMonitor;

namespace Reeve.Infrastructure.IntegrationTests.BabyMonitor;

[Collection("RedisIntegration")]
public sealed class RedisBabyMonitorStreamTests(RedisContainerFixture fixture) : IAsyncLifetime
{
    private StackExchange.Redis.IConnectionMultiplexer _redis = null!;
    public async ValueTask InitializeAsync() => _redis = await fixture.ConnectAsync();
    public ValueTask DisposeAsync() { _redis.Dispose(); return ValueTask.CompletedTask; }
    [Fact]
    public async Task Appended_sound_round_trips_with_redis_entry_time()
    {
        var id = Guid.NewGuid(); var camera = Guid.NewGuid(); var stream = new RedisBabyMonitorStream(_redis);
        await stream.AppendSoundAsync([id], camera, "crying", .8, CancellationToken.None);
        var result = await stream.ReadAfterAsync(id, "0-0", 10, CancellationToken.None);
        result.Should().ContainSingle().Which.Should().BeOfType<BabyMonitorSoundEntry>().Which.CameraDeviceId.Should().Be(camera);
    }

    [Fact]
    public async Task Cursor_is_exclusive_and_malformed_fields_decode_as_unknown()
    {
        var id = Guid.NewGuid(); var db = _redis.GetDatabase(); var key = BabyMonitorRedisKeys.Stream(id);
        var first = await db.StreamAddAsync(key, [new("t", "sound"), new("cam", Guid.NewGuid().ToString("N")), new("cls", "crying"), new("conf", ".8")]);
        await db.StreamAddAsync(key, [new("t", "ack"), new("ep", "not-a-guid"), new("uid", "also-bad")]);
        var stream = new RedisBabyMonitorStream(_redis);
        var afterFirst = await stream.ReadAfterAsync(id, first.ToString(), 10, CancellationToken.None);
        afterFirst.Should().ContainSingle().Which.Should().BeOfType<BabyMonitorUnknownEntry>();
        (await stream.ReadAfterAsync(id, "0-0", 10, CancellationToken.None)).Should().HaveCount(2);
    }

    [Fact]
    public async Task Appends_keep_stream_bounded_and_expiring()
    {
        var id = Guid.NewGuid(); var camera = Guid.NewGuid(); var stream = new RedisBabyMonitorStream(_redis);
        for (var i = 0; i < 1500; i++) await stream.AppendSoundAsync([id], camera, "crying", .8, CancellationToken.None);
        var db = _redis.GetDatabase();
        (await db.StreamLengthAsync(BabyMonitorRedisKeys.Stream(id))).Should().BeLessThanOrEqualTo(1100);
        (await db.KeyTimeToLiveAsync(BabyMonitorRedisKeys.Stream(id))).Should().NotBeNull();
    }
}
