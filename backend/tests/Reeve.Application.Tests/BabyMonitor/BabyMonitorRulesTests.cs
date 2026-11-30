using AwesomeAssertions;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Domain.Entities;

namespace Reeve.Application.Tests.BabyMonitor;

public sealed class BabyMonitorRulesTests
{
    [Fact]
    public void Sensitivity_presets_form_a_monotonic_alarm_threshold()
    {
        var profile = new BabyMonitorProfile(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        BabyMonitorRules Make(BabyMonitorSoundSensitivity sensitivity)
        {
            profile.Configure(new BabyMonitorProfileSettings("Room", Guid.NewGuid(), ["crying"], sensitivity, null, false, 5, 3, null), DateTimeOffset.UtcNow);
            return BabyMonitorRules.From(profile);
        }
        var low = Make(BabyMonitorSoundSensitivity.Low); var medium = Make(BabyMonitorSoundSensitivity.Medium); var high = Make(BabyMonitorSoundSensitivity.High);
        BabyMonitorEpisodeMachine.Run(null, low, [new BabyMonitorSoundInput(DateTimeOffset.UtcNow, low.CameraDeviceId!.Value, "crying", .8)], DateTimeOffset.UtcNow, Guid.NewGuid()).State.Episode.Should().BeNull();
        BabyMonitorEpisodeMachine.Run(null, medium, [new BabyMonitorSoundInput(DateTimeOffset.UtcNow, medium.CameraDeviceId!.Value, "crying", .8)], DateTimeOffset.UtcNow, Guid.NewGuid()).State.Episode.Should().BeNull();
        BabyMonitorEpisodeMachine.Run(null, high, [new BabyMonitorSoundInput(DateTimeOffset.UtcNow, high.CameraDeviceId!.Value, "crying", .8)], DateTimeOffset.UtcNow, Guid.NewGuid()).State.Episode.Should().NotBeNull();
    }

    [Fact]
    public void Each_preset_requires_its_detection_count_and_override_replaces_the_preset()
    {
        var camera = Guid.NewGuid();
        BabyMonitorRules Configure(BabyMonitorSoundSensitivity sensitivity, BabyMonitorSoundOverrideSettings? soundOverride = null)
        {
            var profile = new BabyMonitorProfile(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
            profile.Configure(new BabyMonitorProfileSettings("Room", camera, ["crying"], sensitivity, soundOverride, false, 5, 3, null), DateTimeOffset.UtcNow);
            return BabyMonitorRules.From(profile);
        }
        BabyMonitorMachineState? CountToEpisode(BabyMonitorRules rules, int count)
        {
            BabyMonitorMachineState? state = null;
            for (var index = 0; index < count; index++)
                state = BabyMonitorEpisodeMachine.Run(state, rules,
                    [new BabyMonitorSoundInput(DateTimeOffset.UnixEpoch.AddSeconds(index), camera, "crying", .8)],
                    DateTimeOffset.UnixEpoch.AddSeconds(index), Guid.NewGuid()).State;
            return state;
        }

        CountToEpisode(Configure(BabyMonitorSoundSensitivity.Low), 2)!.Episode.Should().BeNull();
        CountToEpisode(Configure(BabyMonitorSoundSensitivity.Low), 3)!.Episode.Should().NotBeNull();
        CountToEpisode(Configure(BabyMonitorSoundSensitivity.Medium), 1)!.Episode.Should().BeNull();
        CountToEpisode(Configure(BabyMonitorSoundSensitivity.Medium), 2)!.Episode.Should().NotBeNull();
        CountToEpisode(Configure(BabyMonitorSoundSensitivity.High), 1)!.Episode.Should().NotBeNull();
        CountToEpisode(Configure(BabyMonitorSoundSensitivity.Low, new(1, 1, .9)), 1)!.Episode.Should().BeNull();
        CountToEpisode(Configure(BabyMonitorSoundSensitivity.Low, new(1, 1, .8)), 1)!.Episode.Should().NotBeNull();
    }
}
