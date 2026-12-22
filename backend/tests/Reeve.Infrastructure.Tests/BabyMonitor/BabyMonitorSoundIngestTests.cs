using AwesomeAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorSoundIngestTests
{
    private readonly IBabyMonitorCameraIndex index = Substitute.For<IBabyMonitorCameraIndex>();
    private readonly FakeBabyMonitorCluster cluster = new();
    private readonly BabyMonitorTestLogger<BabyMonitorSoundIngest> log = new();
    private readonly BabyMonitorSoundIngest ingest;
    private readonly Guid camera = Guid.NewGuid();
    private readonly Guid crying = Guid.NewGuid();
    private readonly Guid barking = Guid.NewGuid();

    public BabyMonitorSoundIngestTests()
    {
        ingest = new BabyMonitorSoundIngest(index, cluster, log);
        index.GetAsync(Arg.Any<CancellationToken>()).Returns(new BabyMonitorCameraTargets(
            new Dictionary<Guid, IReadOnlyList<(Guid ProfileId, IReadOnlySet<string> SoundClasses)>>
            {
                [camera] = [(crying, Classes("crying")), (barking, Classes("barking"))],
            }));
    }

    [Fact]
    public async Task A_sound_goes_to_the_rooms_that_listen_for_its_class()
    {
        await ingest.OnEventAsync(Sound(camera, "Crying"), CancellationToken.None);

        await cluster.Of(crying).Received(1).OnSoundAsync(camera, Arg.Is<string>(heard => heard.Equals("crying", StringComparison.OrdinalIgnoreCase)), .83);
        cluster.Of(barking).ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("button.singleClick", "crying")]
    [InlineData(DeviceEventTypeTokens.CameraSoundDetected, null)]
    [InlineData(DeviceEventTypeTokens.CameraSoundDetected, "speech")]
    public async Task An_event_no_room_asked_for_reaches_none(string eventType, string? soundClass)
    {
        await ingest.OnEventAsync(Sound(camera, soundClass, eventType), CancellationToken.None);
        await ingest.OnEventAsync(Sound(Guid.NewGuid(), "crying"), CancellationToken.None);

        cluster.Of(crying).ReceivedCalls().Should().BeEmpty();
        cluster.Of(barking).ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_sign_that_somebody_listens_goes_to_every_room_of_the_camera_even_when_one_does_not_answer()
    {
        cluster.Of(crying).OnListeningAsync(camera, null).ThrowsAsync(new TimeoutException());

        await ingest.OnListeningAsync(camera, null, CancellationToken.None);

        await cluster.Of(barking).Received(1).OnListeningAsync(camera, null);
        log.Warnings.Should().ContainSingle();
    }

    private static HashSet<string> Classes(string soundClass) => new(StringComparer.OrdinalIgnoreCase) { soundClass };

    private static DeviceEventSnapshot Sound(Guid cameraId, string? soundClass, string eventType = DeviceEventTypeTokens.CameraSoundDetected) =>
        new(cameraId, eventType, new DeviceEventPayload(Confidence: .83) { SoundClass = soundClass }, DateTimeOffset.UnixEpoch);
}
