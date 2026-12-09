using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class CameraMotionOptions
{
    public const string SectionName = "CameraMotion";

    [Range(0, 120)]
    public int PtzQuietSeconds { get; set; } = 10;
}

[OptionsValidator]
public sealed partial class CameraMotionOptionsAnnotationsValidator : IValidateOptions<CameraMotionOptions>;
