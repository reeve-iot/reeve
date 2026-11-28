using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class WidgetGalleryOptions
{
    public const string SectionName = "Widgets";

    [Range(1, 200)]
    public int GalleryPageSize { get; init; } = 30;

    [Range(1, 120)]
    public int PreviewSessionTtlMinutes { get; init; } = 15;

    [Range(1, 50)]
    public int MaxPreviewSessionsPerUser { get; init; } = 5;
}
