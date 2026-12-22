using Microsoft.EntityFrameworkCore;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Tests.Shared;

internal sealed class StubHomeConfig(Func<HomeConfig?> read, bool managed = false) : IFeatureConfig<HomeConfig>
{
    public string Feature => FeatureKeys.Home;

    public bool IsManaged => managed;

    public HomeConfig? TryGet() => read();

    public void EnsureWritable()
    {
        if (managed)
        {
            throw new FeatureManagedException(Feature);
        }
    }
}

internal static class HomeConfigs
{
    public static IFeatureConfig<HomeConfig> Default => Of(HomeConfigGroup.Unset);

    public static IFeatureConfig<HomeConfig> Of(HomeConfig config) => new StubHomeConfig(() => config);

    public static IFeatureConfig<HomeConfig> Managed(HomeConfig config) => new StubHomeConfig(() => config, managed: true);

    public static IFeatureConfig<HomeConfig> NotServing() => new StubHomeConfig(() => null);

    public static IFeatureConfig<HomeConfig> Over(ReeveDbContext db) => new StubHomeConfig(() => Read(db));

    public static HomeConfig Read(ReeveDbContext db) =>
        db.Homes.AsNoTracking()
            .Where(home => home.Id == SeedIds.HomeId)
            .Select(home => new HomeConfig(
                home.Name, home.Latitude, home.Longitude, home.RadiusMeters, home.TimeZoneId, home.Locale, home.Currency))
            .SingleOrDefault() ?? HomeConfigGroup.Unset;

    public static HomeConfigProvider Provider(HomeConfig? stored = null) =>
        new(new SettableConfigView<HomeConfig>(stored), ManagedFeatureSet.None);

    public static RecordingConfigChangeWriter Writer() => new();
}

internal sealed class RecordingConfigChangeWriter : IConfigChangeWriter
{
    public List<ChangeEntry> Entries { get; } = [];

    public async Task WriteAsync(IReadOnlyCollection<ChangeEntry> entries, Func<Task> write, CancellationToken cancellationToken)
    {
        await write();
        Entries.AddRange(entries);
    }
}
