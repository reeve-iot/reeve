using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.IntegrationTests.BabyMonitor;

[Collection("RedisIntegration")]
public sealed class BabyMonitorSoundIngestRedisTests(RedisContainerFixture fixture) : IAsyncLifetime
{
    private StackExchange.Redis.IConnectionMultiplexer _firstRedis = null!;
    private StackExchange.Redis.IConnectionMultiplexer _secondRedis = null!;

    public async ValueTask InitializeAsync()
    {
        _firstRedis = await fixture.ConnectAsync();
        _secondRedis = await fixture.ConnectAsync();
    }

    public ValueTask DisposeAsync()
    {
        _firstRedis.Dispose();
        _secondRedis.Dispose();
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("event-1", null)]
    [InlineData(null, "vendor-payload")]
    public async Task Replicas_append_one_stream_entry_for_one_identified_sound(string? eventId, string? rawPayload)
    {
        var profile = Guid.NewGuid();
        var camera = Guid.NewGuid();
        var index = FixedCameraIndex.For(camera, profile, "crying");
        var first = CreateIngest(_firstRedis, index);
        var second = CreateIngest(_secondRedis, index);
        var snapshot = Snapshot(camera, eventId, rawPayload);

        await Task.WhenAll(first.OnEventAsync(snapshot, CancellationToken.None),
            second.OnEventAsync(snapshot with { OccurredAtUtc = snapshot.OccurredAtUtc.AddMilliseconds(25) }, CancellationToken.None));

        var entries = await new RedisBabyMonitorStream(_firstRedis).ReadAfterAsync(profile, "0-0", 10, CancellationToken.None);
        entries.Should().ContainSingle().Which.Should().BeOfType<BabyMonitorSoundEntry>()
            .Which.SoundClass.Should().Be("crying");
    }

    [Fact]
    public async Task Identityless_repeated_sound_after_claim_window_can_be_counted_again()
    {
        var profile = Guid.NewGuid();
        var camera = Guid.NewGuid();
        var index = FixedCameraIndex.For(camera, profile, "crying");
        var first = CreateIngest(_firstRedis, index);
        var second = CreateIngest(_secondRedis, index);
        var snapshot = Snapshot(camera, null, null);

        await Task.WhenAll(first.OnEventAsync(snapshot, CancellationToken.None),
            second.OnEventAsync(snapshot, CancellationToken.None));
        await Task.Delay(TimeSpan.FromMilliseconds(2200));
        await first.OnEventAsync(snapshot with { OccurredAtUtc = snapshot.OccurredAtUtc.AddSeconds(3) }, CancellationToken.None);

        (await new RedisBabyMonitorStream(_firstRedis).ReadAfterAsync(profile, "0-0", 10, CancellationToken.None))
            .Should().HaveCount(2);
    }

    [Fact]
    public async Task Identified_sound_remains_claimed_across_replica_delivery_spread()
    {
        var profile = Guid.NewGuid();
        var camera = Guid.NewGuid();
        var index = FixedCameraIndex.For(camera, profile, "crying");
        var first = CreateIngest(_firstRedis, index);
        var second = CreateIngest(_secondRedis, index);
        var snapshot = Snapshot(camera, "event-1", null);

        await first.OnEventAsync(snapshot, CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(2500));
        await second.OnEventAsync(snapshot with { OccurredAtUtc = snapshot.OccurredAtUtc.AddSeconds(3) }, CancellationToken.None);

        (await new RedisBabyMonitorStream(_firstRedis).ReadAfterAsync(profile, "0-0", 10, CancellationToken.None))
            .Should().ContainSingle();
    }

    [Fact]
    public async Task Different_event_identities_each_reach_the_profile_stream()
    {
        var profile = Guid.NewGuid();
        var camera = Guid.NewGuid();
        var ingest = CreateIngest(_firstRedis, FixedCameraIndex.For(camera, profile, "crying"));

        await ingest.OnEventAsync(Snapshot(camera, "event-1", null), CancellationToken.None);
        await ingest.OnEventAsync(Snapshot(camera, "event-2", null), CancellationToken.None);

        (await new RedisBabyMonitorStream(_firstRedis).ReadAfterAsync(profile, "0-0", 10, CancellationToken.None))
            .Should().HaveCount(2);
    }

    [Fact]
    public async Task Profiles_matching_one_camera_and_class_each_receive_the_claimed_event()
    {
        var firstProfile = Guid.NewGuid();
        var secondProfile = Guid.NewGuid();
        var camera = Guid.NewGuid();
        var index = FixedCameraIndex.For(camera, (firstProfile, "crying"), (secondProfile, "crying"));
        var ingest = CreateIngest(_firstRedis, index);

        await ingest.OnEventAsync(Snapshot(camera, "event-1", null), CancellationToken.None);

        var stream = new RedisBabyMonitorStream(_firstRedis);
        (await stream.ReadAfterAsync(firstProfile, "0-0", 10, CancellationToken.None)).Should().ContainSingle();
        (await stream.ReadAfterAsync(secondProfile, "0-0", 10, CancellationToken.None)).Should().ContainSingle();
    }

    [Fact]
    public async Task Identityless_sounds_from_two_cameras_each_reach_their_profile_stream()
    {
        var firstProfile = Guid.NewGuid();
        var secondProfile = Guid.NewGuid();
        var firstCamera = Guid.NewGuid();
        var secondCamera = Guid.NewGuid();
        var targets = new BabyMonitorCameraTargets(new Dictionary<Guid,
            IReadOnlyList<(Guid ProfileId, IReadOnlySet<string> SoundClasses)>>
        {
            [firstCamera] = [(firstProfile, new HashSet<string>(["crying"], StringComparer.OrdinalIgnoreCase))],
            [secondCamera] = [(secondProfile, new HashSet<string>(["crying"], StringComparer.OrdinalIgnoreCase))],
        });
        var firstReplica = CreateIngest(_firstRedis, new FixedCameraIndex(targets));
        var secondReplica = CreateIngest(_secondRedis, new FixedCameraIndex(targets));

        await Task.WhenAll(
            firstReplica.OnEventAsync(Snapshot(firstCamera, null, null), CancellationToken.None),
            secondReplica.OnEventAsync(Snapshot(secondCamera, null, null), CancellationToken.None));

        var stream = new RedisBabyMonitorStream(_firstRedis);
        (await stream.ReadAfterAsync(firstProfile, "0-0", 10, CancellationToken.None)).Should().ContainSingle();
        (await stream.ReadAfterAsync(secondProfile, "0-0", 10, CancellationToken.None)).Should().ContainSingle();
    }

    private static BabyMonitorSoundIngest CreateIngest(StackExchange.Redis.IConnectionMultiplexer redis,
        IBabyMonitorCameraIndex index) => new(index,
        new ClusterBabyMonitorSoundClaim(new Reeve.Infrastructure.Cluster.WindowClaim(new RedisBackedClaims(redis), TestDomainMetrics.Create(), NullLogger<Reeve.Infrastructure.Cluster.WindowClaim>.Instance)),
        new RedisBabyMonitorStream(redis), NullLogger<BabyMonitorSoundIngest>.Instance);

    private static DeviceEventSnapshot Snapshot(Guid camera, string? eventId, string? rawPayload) =>
        new(camera, DeviceEventTypeTokens.CameraSoundDetected,
            new DeviceEventPayload(Confidence: .8) { SoundClass = "crying", EventId = eventId },
            DateTimeOffset.UtcNow, rawPayload);

    private sealed class FixedCameraIndex(BabyMonitorCameraTargets targets) : IBabyMonitorCameraIndex
    {
        public ValueTask<BabyMonitorCameraTargets> GetAsync(CancellationToken ct) => ValueTask.FromResult(targets);

        public static FixedCameraIndex For(Guid camera, Guid profile, string soundClass) =>
            For(camera, (profile, soundClass));

        public static FixedCameraIndex For(Guid camera, params (Guid ProfileId, string SoundClass)[] profiles)
        {
            var targets = profiles.Select(profile => (profile.ProfileId,
                (IReadOnlySet<string>)new HashSet<string>([profile.SoundClass], StringComparer.OrdinalIgnoreCase))).ToArray();
            return new(new BabyMonitorCameraTargets(new Dictionary<Guid,
                IReadOnlyList<(Guid ProfileId, IReadOnlySet<string> SoundClasses)>> { [camera] = targets }));
        }
    }
}
