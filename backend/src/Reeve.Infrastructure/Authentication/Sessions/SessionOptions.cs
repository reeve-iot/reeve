using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Authentication.Sessions;

public sealed class SessionOptions
{
    public const string SectionName = "Sessions";

    [Range(1, 365)]
    public int LifetimeDays { get; set; } = 30;

    public int SlideIntervalMinutes { get; set; } = 60;
}

[OptionsValidator]
public sealed partial class SessionOptionsAnnotationsValidator : IValidateOptions<SessionOptions>;
