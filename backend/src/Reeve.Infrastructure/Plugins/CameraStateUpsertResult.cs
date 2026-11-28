using Reeve.Infrastructure.Cameras.Motion;

namespace Reeve.Infrastructure.Plugins;

internal sealed class CameraStateUpsertResult
{
    public long StateVersion { get; set; }

    public string? OldTypedStateJson { get; set; }

    public double? OldPan { get; set; }

    public double? OldTilt { get; set; }

    public double? OldZoom { get; set; }

    public string? OldPtzPreset { get; set; }

    public bool? OldPtzMoving { get; set; }

    public bool OldHadState { get; set; }

    public CameraPtzMembers Replaced => new(OldPan, OldTilt, OldZoom, OldPtzPreset, OldPtzMoving);
}
