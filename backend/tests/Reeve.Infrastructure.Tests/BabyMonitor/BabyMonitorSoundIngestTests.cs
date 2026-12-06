using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorSoundIngestTests
{
    private readonly IBabyMonitorCameraIndex _index = Substitute.For<IBabyMonitorCameraIndex>();
    private readonly IBabyMonitorSoundClaim _claim = Substitute.For<IBabyMonitorSoundClaim>();
    private readonly IBabyMonitorStream _stream = Substitute.For<IBabyMonitorStream>();
    private readonly BabyMonitorSoundIngest _ingest;
    private readonly Guid _camera = Guid.NewGuid();
    private readonly Guid _firstProfile = Guid.NewGuid();
    private readonly Guid _secondProfile = Guid.NewGuid();

    public BabyMonitorSoundIngestTests()
    {
        _ingest = new BabyMonitorSoundIngest(_index, _claim, _stream,
            NullLogger<BabyMonitorSoundIngest>.Instance);
    }

    [Fact]
    public async Task Camera_not_in_any_profile_does_not_attempt_a_claim()
    {
        SetupTargets();

        await _ingest.OnEventAsync(SoundEvent(), CancellationToken.None);

        await _claim.DidNotReceive().TryClaimAsync(Arg.Any<DeviceEventSnapshot>(), Arg.Any<CancellationToken>());
        await _stream.DidNotReceive().AppendSoundAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<Guid>(),
            Arg.Any<string>(), Arg.Any<double?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("button.singleClick", "crying")]
    [InlineData("camera.soundDetected", null)]
    public async Task Non_sound_event_or_missing_class_is_ignored(string eventType, string? soundClass)
    {
        SetupTargets((_firstProfile, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "crying" }));

        await _ingest.OnEventAsync(SoundEvent(eventType, soundClass), CancellationToken.None);

        await _claim.DidNotReceive().TryClaimAsync(Arg.Any<DeviceEventSnapshot>(), Arg.Any<CancellationToken>());
        await _stream.DidNotReceive().AppendSoundAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<Guid>(),
            Arg.Any<string>(), Arg.Any<double?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Class_not_listed_for_camera_does_not_attempt_a_claim()
    {
        SetupTargets((_firstProfile, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "barking" }));

        await _ingest.OnEventAsync(SoundEvent(), CancellationToken.None);

        await _claim.DidNotReceive().TryClaimAsync(Arg.Any<DeviceEventSnapshot>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Matching_class_ignores_case_and_appends_once_to_each_matching_profile()
    {
        SetupTargets(
            (_firstProfile, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "crying" }),
            (_secondProfile, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "crying", "barking" }));
        var snapshot = SoundEvent(soundClass: "CRYING");
        _claim.TryClaimAsync(snapshot, Arg.Any<CancellationToken>()).Returns(true);

        await _ingest.OnEventAsync(snapshot, CancellationToken.None);

        await _claim.Received(1).TryClaimAsync(snapshot, Arg.Any<CancellationToken>());
        await _stream.Received(1).AppendSoundAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 2 && ids.Contains(_firstProfile) && ids.Contains(_secondProfile)),
            _camera, "CRYING", .83, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Lost_claim_does_not_append_to_profile_streams()
    {
        SetupTargets((_firstProfile, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "crying" }));
        var snapshot = SoundEvent();
        _claim.TryClaimAsync(snapshot, Arg.Any<CancellationToken>()).Returns(false);

        await _ingest.OnEventAsync(snapshot, CancellationToken.None);

        await _claim.Received(1).TryClaimAsync(snapshot, Arg.Any<CancellationToken>());
        await _stream.DidNotReceive().AppendSoundAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<Guid>(),
            Arg.Any<string>(), Arg.Any<double?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Redis_claim_failure_degrades_open_and_appends_the_detection()
    {
        SetupTargets((_firstProfile, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "crying" }));
        var snapshot = SoundEvent();
        using var rig = new WindowClaimRig(new FakeRedisClaims { Throw = new RedisConnectionException(ConnectionFailureType.UnableToConnect, CommandFlags.None, "Redis unavailable", null, CommandStatus.Unknown) });
        var ingest = new BabyMonitorSoundIngest(_index, new ClusterBabyMonitorSoundClaim(rig.Claim), _stream,
            NullLogger<BabyMonitorSoundIngest>.Instance);

        await ingest.OnEventAsync(snapshot, CancellationToken.None);

        await _stream.Received(1).AppendSoundAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(_firstProfile)), _camera, "crying", .83,
            Arg.Any<CancellationToken>());
    }

    private void SetupTargets(params (Guid ProfileId, IReadOnlySet<string> SoundClasses)[] profiles)
    {
        var byCamera = profiles.Length == 0
            ? new Dictionary<Guid, IReadOnlyList<(Guid ProfileId, IReadOnlySet<string> SoundClasses)>>()
            : new Dictionary<Guid, IReadOnlyList<(Guid ProfileId, IReadOnlySet<string> SoundClasses)>>
            {
                [_camera] = profiles.Select(profile => (profile.ProfileId, profile.SoundClasses)).ToArray()
            };
        _index.GetAsync(Arg.Any<CancellationToken>()).Returns(new BabyMonitorCameraTargets(byCamera));
    }

    private DeviceEventSnapshot SoundEvent(string eventType = DeviceEventTypeTokens.CameraSoundDetected,
        string? soundClass = "crying") => new(_camera, eventType,
            new DeviceEventPayload(Confidence: .83) { SoundClass = soundClass }, DateTimeOffset.UtcNow);
}
