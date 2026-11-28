using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginAuthoring.Building;

/// <summary>Fluent builder for a <see cref="MediaPlayerDevice"/>. Inputs must ALREADY be canonical: a driver
/// maps its vendor state to a token and converts volume to percent before calling.</summary>
public sealed class MediaPlayerDeviceBuilder : CanonicalDeviceBuilderBase<MediaPlayerDeviceBuilder>
{
    private string? _state;
    private int? _volumePercent;
    private bool? _isMuted;
    private string? _source;
    private string? _soundMode;
    private string? _mediaTitle;
    private string? _mediaArtist;
    private string? _command;
    private double? _position;
    private double? _duration;

    internal MediaPlayerDeviceBuilder(Guid id, string sourceId, string friendlyName)
        : base(id, sourceId, friendlyName)
    {
    }

    /// <summary>Sets the canonical playback state (Enum, <c>mediaPlayer.state</c>) from <see cref="MediaPlayerStateTokens"/>.</summary>
    public MediaPlayerDeviceBuilder WithState(string? token)
    {
        _state = token;
        return this;
    }

    /// <summary>Sets the volume in canonical <b>percent</b> 0–100 (<see cref="CanonicalUnits.Percent"/>, <c>mediaPlayer.volume</c>).</summary>
    public MediaPlayerDeviceBuilder WithVolumePercent(int? percent)
    {
        _volumePercent = percent;
        return this;
    }

    /// <summary>Sets the mute state (Toggle, <c>mediaPlayer.isMuted</c>).</summary>
    public MediaPlayerDeviceBuilder WithIsMuted(bool? isMuted)
    {
        _isMuted = isMuted;
        return this;
    }

    /// <summary>Sets the active input/source (OpenEnum, <c>mediaPlayer.source</c>) — a driver-supplied name.</summary>
    public MediaPlayerDeviceBuilder WithSource(string? source)
    {
        _source = source;
        return this;
    }

    /// <summary>Sets the active sound/audio mode (OpenEnum, <c>mediaPlayer.soundMode</c>) — a driver-supplied name.</summary>
    public MediaPlayerDeviceBuilder WithSoundMode(string? soundMode)
    {
        _soundMode = soundMode;
        return this;
    }

    /// <summary>Sets the now-playing media title (Text, read-only, <c>mediaPlayer.mediaTitle</c>).</summary>
    public MediaPlayerDeviceBuilder WithMediaTitle(string? title)
    {
        _mediaTitle = title;
        return this;
    }

    /// <summary>Sets the now-playing media artist (Text, read-only, <c>mediaPlayer.mediaArtist</c>).</summary>
    public MediaPlayerDeviceBuilder WithMediaArtist(string? artist)
    {
        _mediaArtist = artist;
        return this;
    }

    /// <summary>Sets the transport command (<c>mediaPlayer.command</c>) from
    /// <see cref="MediaPlayerCommandTokens"/>.</summary>
    public MediaPlayerDeviceBuilder WithCommand(string? token)
    {
        _command = token;
        return this;
    }

    /// <summary>Sets the current playback position in seconds (Number, writable = seek, <c>mediaplayer.position</c>).</summary>
    public MediaPlayerDeviceBuilder WithPosition(double? seconds) { _position = seconds; return this; }

    /// <summary>Sets the total media duration in seconds (Number, read-only, <c>mediaplayer.duration</c>).</summary>
    public MediaPlayerDeviceBuilder WithDuration(double? seconds) { _duration = seconds; return this; }

    /// <summary>Builds the canonical <see cref="MediaPlayerDevice"/>.</summary>
    public MediaPlayerDevice Build() =>
        new(Id, SourceId, FriendlyName, OnlineValue, LastUpdateUtcValue,
            _state, _volumePercent, _isMuted, _source, _soundMode, _mediaTitle, _mediaArtist, _command,
            UnmappedOrNull, _position, _duration);
}
