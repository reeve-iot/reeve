namespace Reeve.Infrastructure.Configuration;

public sealed class CameraMediaPlaneOptions
{
    public const string SectionName = "Cameras:MediaPlane";

    public static readonly TimeSpan LadderStep = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan MaxPathReadyWait = LadderStep * 4;

    public List<string> ViewerStunUrls { get; set; } = [];

    public Uri? IngestAddress { get; set; }

    public TimeSpan PathReadyWait { get; set; } = TimeSpan.FromSeconds(4);

    public TimeSpan IngestCandidateGrace { get; set; } = TimeSpan.FromMilliseconds(750);

    public int IngestCapacity { get; set; } = 32;
}
