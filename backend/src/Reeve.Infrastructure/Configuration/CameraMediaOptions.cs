namespace Reeve.Infrastructure.Configuration;

public sealed class CameraMediaOptions
{
    public const string SectionName = "Cameras:Media";

    private const int DefaultMaxViewers = 3;
    private const int DefaultSnapshotTimeoutSeconds = 5;
    private const int DefaultStreamHeadTimeoutSeconds = 15;
    private const int DefaultParameterSetGraceSeconds = 6;
    private const int DefaultEventClipTimeoutSeconds = 60;
    private const int DefaultMaxEventMedia = 4;

    public int MaxViewersPerCamera { get; init; } = DefaultMaxViewers;

    public int MaxEventMediaPerCamera { get; init; } = DefaultMaxEventMedia;

    public int SnapshotTimeoutSeconds { get; init; } = DefaultSnapshotTimeoutSeconds;

    public int EventClipTimeoutSeconds { get; init; } = DefaultEventClipTimeoutSeconds;

    public int StreamHeadTimeoutSeconds { get; init; } = DefaultStreamHeadTimeoutSeconds;

    public int ParameterSetGraceSeconds { get; init; } = DefaultParameterSetGraceSeconds;

    public int MaxViewers => MaxViewersPerCamera <= 0 ? DefaultMaxViewers : MaxViewersPerCamera;

    public int MaxEventMedia => MaxEventMediaPerCamera <= 0 ? DefaultMaxEventMedia : MaxEventMediaPerCamera;

    public TimeSpan SnapshotTimeout => TimeSpan.FromSeconds(
        SnapshotTimeoutSeconds <= 0 ? DefaultSnapshotTimeoutSeconds : SnapshotTimeoutSeconds);

    public TimeSpan EventClipTimeout => TimeSpan.FromSeconds(
        EventClipTimeoutSeconds <= 0 ? DefaultEventClipTimeoutSeconds : EventClipTimeoutSeconds);

    public TimeSpan StreamHeadTimeout => TimeSpan.FromSeconds(
        StreamHeadTimeoutSeconds <= 0 ? DefaultStreamHeadTimeoutSeconds : StreamHeadTimeoutSeconds);

    public TimeSpan ParameterSetGrace => TimeSpan.FromSeconds(
        ParameterSetGraceSeconds < 0 ? DefaultParameterSetGraceSeconds : ParameterSetGraceSeconds);
}
