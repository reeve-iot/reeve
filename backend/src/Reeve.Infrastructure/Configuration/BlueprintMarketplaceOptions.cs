using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class BlueprintMarketplaceOptions
{
    public const string SectionName = "Blueprints:Marketplace";

    [Range(1, 100)]
    public int KeepLastVersions { get; init; } = 5;

    [Range(1, 200)]
    public int MarketplacePageSize { get; init; } = 30;

    [Range(1, 365)]
    public int RecentUpdatesDays { get; init; } = 30;
}
