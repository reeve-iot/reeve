using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class BabyMonitorProfileTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 23, 20, 0, 0, TimeSpan.Zero);

    private static BabyMonitorProfileSettings Settings(
        IReadOnlyCollection<string>? soundClasses = null,
        bool motionEnabled = true,
        int motionMinSeconds = 20,
        int quietMinutes = 3,
        int? reminderMinutes = null,
        BabyMonitorSoundOverrideSettings? soundOverride = null,
        string name = "Zosia's room")
        => new(name, Guid.NewGuid(), soundClasses ?? ["crying"], BabyMonitorSoundSensitivity.Medium, soundOverride,
            motionEnabled, motionMinSeconds, quietMinutes, reminderMinutes);

    private static BabyMonitorProfile NewProfile() => new(Guid.NewGuid(), Guid.NewGuid(), Now);

    [Fact]
    public void A_profile_reacting_to_nothing_is_refused()
    {
        var profile = NewProfile();

        var act = () => profile.Configure(Settings(soundClasses: [], motionEnabled: false), Now);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Sound_classes_are_trimmed_blank_dropped_and_deduplicated_ignoring_case()
    {
        var profile = NewProfile();

        profile.Configure(Settings(soundClasses: [" crying ", "Crying", "", "scream"]), Now);

        profile.SoundClasses.Should().BeEquivalentTo(["crying", "scream"]);
    }

    [Fact]
    public void A_sound_class_longer_than_the_event_log_column_is_refused()
    {
        var profile = NewProfile();

        var act = () => profile.Configure(Settings(soundClasses: [new string('x', BabyMonitorProfile.MaxSoundClassLength + 1)]), Now);

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(4, 3, null)]
    [InlineData(601, 3, null)]
    [InlineData(20, 0, null)]
    [InlineData(20, 61, null)]
    [InlineData(20, 3, 0)]
    [InlineData(20, 3, 121)]
    public void Timings_outside_their_bounds_are_refused(int motionMinSeconds, int quietMinutes, int? reminderMinutes)
    {
        var profile = NewProfile();

        var act = () => profile.Configure(Settings(motionMinSeconds: motionMinSeconds, quietMinutes: quietMinutes, reminderMinutes: reminderMinutes), Now);

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(0, 10, 0.5)]
    [InlineData(2, 0, 0.5)]
    [InlineData(2, 10, 1.5)]
    [InlineData(2, 10, double.NaN)]
    [InlineData(21, 300, 0.5)]
    public void An_out_of_range_sound_override_is_refused(int count, int windowSeconds, double minConfidence)
    {
        var profile = NewProfile();

        var act = () => profile.Configure(Settings(soundOverride: new(count, windowSeconds, minConfidence)), Now);

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(5, 3, null)]
    [InlineData(600, 3, null)]
    [InlineData(20, 1, null)]
    [InlineData(20, 60, null)]
    [InlineData(20, 3, 1)]
    [InlineData(20, 3, 120)]
    public void Timings_at_their_bounds_are_accepted(int motionMinSeconds, int quietMinutes, int? reminderMinutes)
    {
        var profile = NewProfile();

        var act = () => profile.Configure(Settings(motionMinSeconds: motionMinSeconds, quietMinutes: quietMinutes, reminderMinutes: reminderMinutes), Now);

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData(1, 10, 0.5)]
    [InlineData(5, 10, 0.5)]
    [InlineData(1, 1, 0.5)]
    [InlineData(2, 300, 0.5)]
    [InlineData(2, 10, 0.0)]
    [InlineData(2, 10, 1.0)]
    public void Sound_override_bounds_are_accepted(int count, int windowSeconds, double minConfidence)
    {
        var profile = NewProfile();

        var act = () => profile.Configure(Settings(soundOverride: new(count, windowSeconds, minConfidence)), Now);

        act.Should().NotThrow();
    }

    [Fact]
    public void Sound_override_count_must_be_reachable_for_identityless_camera_events()
    {
        var profile = NewProfile();

        var unreachable = () => profile.Configure(Settings(soundOverride: new(5, 5, .5)), Now);
        var reachable = () => profile.Configure(Settings(soundOverride: new(3, 5, .5)), Now);

        unreachable.Should().Throw<ArgumentException>().WithMessage("Detections cannot exceed 3 for this window.*");
        reachable.Should().NotThrow();
    }

    [Theory]
    [InlineData(4, 5)]
    [InlineData(6, 10)]
    [InlineData(2, 2)]
    public void Unreachable_sound_overrides_for_identityless_cameras_are_refused(int count, int windowSeconds)
    {
        var profile = NewProfile();

        var act = () => profile.Configure(Settings(soundOverride: new(count, windowSeconds, .5)), Now);

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(3, 5)]
    [InlineData(5, 10)]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(20, 39)]
    public void Reachable_sound_overrides_for_identityless_cameras_are_accepted(int count, int windowSeconds)
    {
        var profile = NewProfile();

        var act = () => profile.Configure(Settings(soundOverride: new(count, windowSeconds, 0.5)), Now);

        act.Should().NotThrow();
    }

    [Fact]
    public void A_blank_name_is_refused()
    {
        var profile = NewProfile();

        var act = () => profile.Configure(Settings(name: "   "), Now);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_name_longer_than_the_limit_is_refused()
    {
        var profile = NewProfile();

        var act = () => profile.Configure(Settings(name: new string('x', BabyMonitorProfile.MaxNameLength + 1)), Now);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_control_character_in_the_name_is_refused()
    {
        var profile = NewProfile();

        var act = () => profile.Configure(Settings(name: "Zosia's\u0007room"), Now);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void An_empty_camera_id_is_refused()
    {
        var profile = NewProfile();
        var settings = Settings() with { CameraDeviceId = Guid.Empty };

        var act = () => profile.Configure(settings, Now);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void More_sound_classes_than_the_limit_is_refused()
    {
        var profile = NewProfile();
        var soundClasses = Enumerable.Range(0, BabyMonitorProfile.MaxSoundClasses + 1).Select(i => $"class{i}").ToArray();

        var act = () => profile.Configure(Settings(soundClasses: soundClasses), Now);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_control_character_in_a_sound_class_is_refused()
    {
        var profile = NewProfile();

        var act = () => profile.Configure(Settings(soundClasses: ["cry\u0007ing"]), Now);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void A_comma_in_a_sound_class_is_refused()
    {
        var profile = NewProfile();

        var act = () => profile.Configure(Settings(soundClasses: ["crying,laughing"]), Now);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Configure_stores_every_field_it_was_given()
    {
        var profile = NewProfile();
        var settings = new BabyMonitorProfileSettings(
            "Nursery",
            Guid.NewGuid(),
            ["crying", "laughing"],
            BabyMonitorSoundSensitivity.High,
            new BabyMonitorSoundOverrideSettings(3, 15, 0.75),
            true,
            45,
            7,
            30);

        profile.Configure(settings, Now);

        profile.Name.Should().Be(settings.Name);
        profile.CameraDeviceId.Should().Be(settings.CameraDeviceId);
        profile.SoundClasses.Should().BeEquivalentTo(settings.SoundClasses);
        profile.SoundSensitivity.Should().Be(settings.SoundSensitivity);
        profile.SoundOverrideCount.Should().Be(settings.SoundOverride!.Count);
        profile.SoundOverrideWindowSeconds.Should().Be(settings.SoundOverride.WindowSeconds);
        profile.SoundOverrideMinConfidence.Should().Be(settings.SoundOverride.MinConfidence);
        profile.MotionEnabled.Should().Be(settings.MotionEnabled);
        profile.MotionMinSeconds.Should().Be(settings.MotionMinSeconds);
        profile.QuietMinutes.Should().Be(settings.QuietMinutes);
        profile.ReminderMinutes.Should().Be(settings.ReminderMinutes);
    }

    [Fact]
    public void Every_configuration_moves_the_version_on()
    {
        var profile = NewProfile();

        profile.Configure(Settings(), Now);
        var first = profile.Version;
        profile.Configure(Settings(name: "Twins"), Now.AddMinutes(1));

        profile.Version.Should().BeGreaterThan(first);
        profile.UpdatedAtUtc.Should().Be(Now.AddMinutes(1));
    }

    [Fact]
    public void Setting_members_reports_exactly_who_joined_and_who_left()
    {
        var profile = NewProfile();
        var jamie = Guid.NewGuid();
        var alex = Guid.NewGuid();
        var babysitter = Guid.NewGuid();
        profile.SetMembers([jamie, alex]);

        var change = profile.SetMembers([alex, babysitter, babysitter]);

        change.Added.Select(m => m.UserId).Should().BeEquivalentTo([babysitter]);
        change.Removed.Select(m => m.UserId).Should().BeEquivalentTo([jamie]);
        profile.Members.Select(m => m.UserId).Should().BeEquivalentTo([alex, babysitter]);
    }

    [Fact]
    public void SetMembers_with_a_null_collection_is_refused()
    {
        var profile = NewProfile();

        var act = () => profile.SetMembers(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void SetMembers_drops_empty_guids_and_moves_the_version_on_only_when_the_set_changes()
    {
        var profile = NewProfile();
        var user = Guid.NewGuid();

        var firstChange = profile.SetMembers([user, Guid.Empty]);
        var versionAfterFirstChange = profile.Version;
        var noopChange = profile.SetMembers([user]);

        profile.Members.Select(m => m.UserId).Should().BeEquivalentTo([user]);
        firstChange.Added.Should().ContainSingle();
        versionAfterFirstChange.Should().BeGreaterThan(0);
        noopChange.Added.Should().BeEmpty();
        noopChange.Removed.Should().BeEmpty();
        profile.Version.Should().Be(versionAfterFirstChange);
    }
}
