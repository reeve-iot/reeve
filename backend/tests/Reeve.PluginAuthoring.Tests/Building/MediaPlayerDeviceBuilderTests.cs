using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Building;

namespace Reeve.PluginAuthoring.Tests.Building;

public sealed class MediaPlayerDeviceBuilderTests
{
    private static readonly Guid _deviceId = Guid.Parse("99999999-2222-3333-4444-555555555555");
    private const string SourceId = "media-source";
    private const string FriendlyName = "Living Room Speaker";

    [Fact]
    public void Build_produces_MediaPlayerDevice_with_state_volume_and_muted_from_inputs()
    {
        var player = CanonicalDeviceBuilder
            .MediaPlayer(_deviceId, SourceId, FriendlyName)
            .WithState(MediaPlayerStateTokens.Playing)
            .WithVolumePercent(75)
            .WithIsMuted(false)
            .Build();

        player.Should().BeOfType<MediaPlayerDevice>(
            because: "Build() must return a real MediaPlayerDevice, never a dictionary or wrapper");
        player.State.Should().Be(MediaPlayerStateTokens.Playing);
        player.Volume.Should().Be(75);
        player.IsMuted.Should().Be(false);
    }

    [Fact]
    public void Build_is_a_canonical_device_of_type_media_player()
    {
        var player = CanonicalDeviceBuilder.MediaPlayer(_deviceId, SourceId, FriendlyName).Build();

        player.Should().BeAssignableTo<CanonicalDevice>();
        player.Type.Should().Be(DeviceType.MediaPlayer);
    }

    [Fact]
    public void Build_preserves_identity_and_defaults_online_true()
    {
        var player = CanonicalDeviceBuilder.MediaPlayer(_deviceId, SourceId, FriendlyName).Build();

        player.Id.Should().Be(_deviceId);
        player.SourceId.Should().Be(SourceId);
        player.FriendlyName.Should().Be(FriendlyName);
        player.Online.Should().BeTrue();
    }

    [Fact]
    public void Build_leaves_unset_capabilities_null()
    {
        var player = CanonicalDeviceBuilder.MediaPlayer(_deviceId, SourceId, FriendlyName).Build();

        player.State.Should().BeNull();
        player.Volume.Should().BeNull();
        player.IsMuted.Should().BeNull();
        player.Source.Should().BeNull();
        player.SoundMode.Should().BeNull();
        player.MediaTitle.Should().BeNull();
        player.MediaArtist.Should().BeNull();
        player.Command.Should().BeNull();
    }

    [Fact]
    public void Build_sets_source_soundmode_and_now_playing_metadata()
    {
        var player = CanonicalDeviceBuilder
            .MediaPlayer(_deviceId, SourceId, FriendlyName)
            .WithSource("HDMI 1")
            .WithSoundMode("Movie")
            .WithMediaTitle("Yellow")
            .WithMediaArtist("Coldplay")
            .Build();

        player.Source.Should().Be("HDMI 1");
        player.SoundMode.Should().Be("Movie");
        player.MediaTitle.Should().Be("Yellow");
        player.MediaArtist.Should().Be("Coldplay");
    }

    [Fact]
    public void Build_carries_a_transport_command_token()
    {
        var player = CanonicalDeviceBuilder
            .MediaPlayer(_deviceId, SourceId, FriendlyName)
            .WithCommand(MediaPlayerCommandTokens.Pause)
            .Build();

        player.Command.Should().Be(MediaPlayerCommandTokens.Pause);
    }

    [Fact]
    public void Build_carries_position_and_duration_in_seconds()
    {
        var player = CanonicalDeviceBuilder
            .MediaPlayer(_deviceId, SourceId, FriendlyName)
            .WithPosition(45.0)
            .WithDuration(213.0)
            .Build();

        player.Position.Should().Be(45.0, "WithPosition sets the seek offset in seconds");
        player.Duration.Should().Be(213.0, "WithDuration sets the total track length in seconds");
    }

    [Fact]
    public void Build_leaves_position_and_duration_null_when_not_set()
    {
        var player = CanonicalDeviceBuilder
            .MediaPlayer(_deviceId, SourceId, FriendlyName)
            .Build();

        player.Position.Should().BeNull();
        player.Duration.Should().BeNull();
    }
}
