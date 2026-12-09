using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class WidgetGalleryOptions
{
    public const string SectionName = "Widgets";

    [Range(1, 200)]
    public int GalleryPageSize { get; set; } = 30;

    [Range(1, 120)]
    public int PreviewSessionTtlMinutes { get; set; } = 15;

    [Range(1, 50)]
    public int MaxPreviewSessionsPerUser { get; set; } = 5;
}

[OptionsValidator]
public sealed partial class WidgetGalleryOptionsAnnotationsValidator : IValidateOptions<WidgetGalleryOptions>;
