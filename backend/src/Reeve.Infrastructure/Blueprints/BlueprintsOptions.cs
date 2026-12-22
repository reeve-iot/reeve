namespace Reeve.Infrastructure.Blueprints;

public sealed class BlueprintsOptions
{
    public const string SectionName = "Blueprints";
    public int MaxManifestSizeBytes { get; set; } = 2 * 1024 * 1024;

    public int EffectiveMaxManifestSizeBytes => MaxManifestSizeBytes > 0 ? MaxManifestSizeBytes : 2 * 1024 * 1024;

    public int ValidationHourOfDay { get; set; } = 3;
}
