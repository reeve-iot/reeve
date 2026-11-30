using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.Motion;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Cameras.Motion;

[Collection("RedisIntegration")]
public sealed class RedisMotionStretchStoreTests(RedisContainerFixture redisFixture) : IAsyncLifetime
{
    private readonly Guid camera = Guid.NewGuid();
    private readonly List<IConnectionMultiplexer> connections = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        foreach (var connection in connections)
        {
            connection.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private async Task<RedisMotionStretchStore> NewStore()
    {
        var connection = await redisFixture.ConnectAsync();
        connections.Add(connection);
        return new RedisMotionStretchStore(connection);
    }

    private IDatabase Db => connections[0].GetDatabase();

    private static MotionStretchRecord Candidate(MotionStretchMode mode = MotionStretchMode.Counted) =>
        new(Guid.NewGuid(), DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), mode);

    [Fact]
    public async Task Two_concurrent_starts_on_one_camera_yield_one_stretch()
    {
        var replicaA = await NewStore();
        var replicaB = await NewStore();
        var candidateA = Candidate();
        var candidateB = Candidate();

        var running = await Task.WhenAll(
            replicaA.StartOrExtendAsync(camera, candidateA, default),
            replicaB.StartOrExtendAsync(camera, candidateB, default));

        running.Count(previous => previous is null).Should().Be(1, "exactly one contender created the stretch");
        var winner = running[0] is null ? candidateA : candidateB;
        var loser = running[0] is null ? running[1]! : running[0]!;
        loser.StretchId.Should().Be(winner.StretchId, "the other saw the stretch that won");
        MotionStretchRecord.TryDecode(await Db.StringGetAsync(MotionKeys.Run(camera)), out var held).Should().BeTrue();
        held.Should().Be(winner);
    }

    [Fact]
    public async Task Every_heartbeat_holds_the_key_for_six_seconds_from_now_and_not_from_the_stretch_start()
    {
        var store = await NewStore();
        await store.StartOrExtendAsync(camera, Candidate(), default);
        var key = MotionKeys.Run(camera);

        await Db.KeyExpireAsync(key, TimeSpan.FromSeconds(2));
        (await Db.KeyTimeToLiveAsync(key))!.Value.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(2));
        var running = await store.StartOrExtendAsync(camera, Candidate(), default);

        running.Should().NotBeNull();
        (await Db.KeyTimeToLiveAsync(key))!.Value.Should().BeGreaterThan(TimeSpan.FromSeconds(5))
            .And.BeLessThanOrEqualTo(CameraMotionReporting.Hold);
    }

    [Fact]
    public async Task A_stretch_expires_six_seconds_after_its_last_extension()
    {
        var store = await NewStore();
        await store.StartOrExtendAsync(camera, Candidate(), default);

        await Task.Delay(TimeSpan.FromSeconds(3));
        await store.StartOrExtendAsync(camera, Candidate(), default);

        await Task.Delay(TimeSpan.FromSeconds(4));
        (await Db.KeyExistsAsync(MotionKeys.Run(camera))).Should().BeTrue();

        await Task.Delay(TimeSpan.FromSeconds(2.5));
        (await Db.KeyExistsAsync(MotionKeys.Run(camera))).Should().BeFalse();
        (await store.StartOrExtendAsync(camera, Candidate(), default)).Should().BeNull("the next heartbeat starts a new stretch");
    }

    [Fact]
    public async Task A_masked_stretch_is_reported_back_as_masked()
    {
        var store = await NewStore();
        await store.StartOrExtendAsync(camera, Candidate(MotionStretchMode.Masked), default);

        var running = await store.StartOrExtendAsync(camera, Candidate(), default);

        running!.Mode.Should().Be(MotionStretchMode.Masked);
    }

    [Fact]
    public async Task The_expected_end_only_moves_forward_and_only_for_a_stretch_in_the_index()
    {
        var store = await NewStore();
        var stretch = Guid.NewGuid();
        var member = MotionKeys.DueMember(camera, stretch);
        var first = DateTimeOffset.UtcNow.AddSeconds(6);
        await store.StartOrExtendAsync(camera, Candidate(), default);

        await store.ExtendDueAsync(camera, stretch, first, default);
        (await Db.SortedSetScoreAsync(MotionKeys.Due, member)).Should().BeNull("a stretch the opener has not indexed is not added");

        await Db.SortedSetAddAsync(MotionKeys.Due, member, first.ToUnixTimeMilliseconds());
        try
        {
            await store.ExtendDueAsync(camera, stretch, first.AddSeconds(2), default);
            (await Db.SortedSetScoreAsync(MotionKeys.Due, member)).Should().Be(first.AddSeconds(2).ToUnixTimeMilliseconds());

            await store.ExtendDueAsync(camera, stretch, first.AddSeconds(-1), default);
            (await Db.SortedSetScoreAsync(MotionKeys.Due, member)).Should().Be(first.AddSeconds(2).ToUnixTimeMilliseconds(),
                "a heartbeat that arrives late must not pull the end back");
        }
        finally
        {
            await Db.SortedSetRemoveAsync(MotionKeys.Due, member);
        }
    }

    [Fact]
    public async Task The_first_ptz_signal_opens_a_window_whose_key_outlives_it_by_one_hold()
    {
        var store = await NewStore();
        var now = DateTimeOffset.UtcNow;

        await store.RecordPtzSignalAsync(camera, now, now.AddSeconds(10), now, default);

        var window = await store.GetPtzWindowAsync(camera, default);
        window!.Value.From.ToUnixTimeMilliseconds().Should().Be(now.ToUnixTimeMilliseconds());
        window.Value.Until.ToUnixTimeMilliseconds().Should().Be(now.AddSeconds(10).ToUnixTimeMilliseconds());
        var lifetime = (await Db.KeyTimeToLiveAsync(MotionKeys.Ptz(camera)))!.Value;
        lifetime.Should().BeGreaterThan(TimeSpan.FromSeconds(15)).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(16));
    }

    [Fact]
    public async Task A_later_signal_keeps_the_window_start_and_extends_its_end_and_its_key()
    {
        var store = await NewStore();
        var now = DateTimeOffset.UtcNow;
        await store.RecordPtzSignalAsync(camera, now.AddSeconds(-4), now.AddSeconds(6), now, default);

        await store.RecordPtzSignalAsync(camera, now, now.AddSeconds(16), now, default);

        var window = await store.GetPtzWindowAsync(camera, default);
        window!.Value.From.ToUnixTimeMilliseconds().Should().Be(now.AddSeconds(-4).ToUnixTimeMilliseconds(), "the window began with the first signal");
        window.Value.Until.ToUnixTimeMilliseconds().Should().Be(now.AddSeconds(16).ToUnixTimeMilliseconds());
        (await Db.KeyTimeToLiveAsync(MotionKeys.Ptz(camera)))!.Value.Should().BeGreaterThan(TimeSpan.FromSeconds(21));
    }

    [Fact]
    public async Task A_signal_that_would_end_sooner_does_not_shorten_the_key()
    {
        var store = await NewStore();
        var now = DateTimeOffset.UtcNow;
        await store.RecordPtzSignalAsync(camera, now, now.AddSeconds(20), now, default);

        await store.RecordPtzSignalAsync(camera, now, now.AddSeconds(2), now, default);

        (await Db.KeyTimeToLiveAsync(MotionKeys.Ptz(camera)))!.Value.Should().BeGreaterThan(TimeSpan.FromSeconds(25));
    }

    [Fact]
    public async Task A_camera_with_no_ptz_signal_has_no_window()
    {
        var store = await NewStore();

        (await store.GetPtzWindowAsync(camera, default)).Should().BeNull();
    }

    [Fact]
    public async Task A_half_written_ptz_window_is_no_window()
    {
        var store = await NewStore();
        await Db.HashSetAsync(MotionKeys.Ptz(camera), "quiet_from", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await Db.KeyExpireAsync(MotionKeys.Ptz(camera), TimeSpan.FromSeconds(30));

        (await store.GetPtzWindowAsync(camera, default)).Should().BeNull();
    }

    [Fact]
    public async Task Lagging_heartbeats_through_the_gate_on_a_real_redis_are_kept_and_make_one_stretch()
    {
        var store = await NewStore();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var opener = new RecordingOpener();
        var gate = new CameraMotionGate(store, opener, clock, new StoppedNeverLifetime(), NullLogger<CameraMotionGate>.Instance);

        for (var i = 0; i < 4; i++)
        {
            await gate.OnHeartbeatAsync(camera, DeviceTypes.Camera, clock.GetUtcNow().AddSeconds(-5), default);
            clock.Advance(CameraMotionReporting.RepeatEvery);
        }

        opener.Opened.Should().Be(1);
        (await Db.KeyTimeToLiveAsync(MotionKeys.Run(camera)))!.Value.Should().BeGreaterThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_heartbeat_with_an_unreachable_redis_is_dropped_without_throwing_or_opening_a_stretch()
    {
        var options = ConfigurationOptions.Parse("127.0.0.1:1");
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 200;
        options.SyncTimeout = 200;
        options.AsyncTimeout = 200;
        using var unreachable = await ConnectionMultiplexer.ConnectAsync(options);
        var opener = new RecordingOpener();
        var gate = new CameraMotionGate(
            new RedisMotionStretchStore(unreachable), opener,
            new FakeTimeProvider(DateTimeOffset.UtcNow), new StoppedNeverLifetime(), NullLogger<CameraMotionGate>.Instance);

        var act = () => gate.OnHeartbeatAsync(camera, DeviceTypes.Camera, null, default);

        await act.Should().NotThrowAsync();
        opener.Opened.Should().Be(0);
    }

    private sealed class RecordingOpener : IMotionStretchOpener
    {
        public int Opened { get; private set; }

        public Task OpenAsync(Guid cameraId, Guid stretchId, DateTimeOffset onset, DateTimeOffset arrival, CancellationToken cancellationToken)
        {
            Opened++;
            return Task.CompletedTask;
        }
    }

    private sealed class StoppedNeverLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }
}
