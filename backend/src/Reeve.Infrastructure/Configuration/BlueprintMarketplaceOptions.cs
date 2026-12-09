using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class BlueprintMarketplaceOptions
{
    public const string SectionName = "Blueprints:Marketplace";

    [Range(1, 100)]
    public int KeepLastVersions { get; set; } = 5;

    [Range(1, 200)]
    public int MarketplacePageSize { get; set; } = 30;

    [Range(1, 365)]
    public int RecentUpdatesDays { get; set; } = 30;
}
