using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class CameraMotionOptions
{
    public const string SectionName = "CameraMotion";

    [Range(0, 120)]
    public int PtzQuietSeconds { get; init; } = 10;
}
