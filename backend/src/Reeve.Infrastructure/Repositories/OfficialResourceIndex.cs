using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Repositories;

internal static class OfficialResourceIndex
{
    public static bool Is(ResourceIndex index) => string.Equals(index.Url, SeedIds.OfficialIndexUrl, StringComparison.OrdinalIgnoreCase);
}
