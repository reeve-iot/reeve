using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class ColumnDefaultsTests
{
    private const string ModelOnly = "Host=localhost;Database=model-only;Username=none;Password=none";

    public static TheoryData<Type, string, object> Defaults => new()
    {
        { typeof(PluginInstance), nameof(PluginInstance.ConfigRevision), 0L },
        { typeof(LogicalDevice), nameof(LogicalDevice.IsFriendlyNameUserSet), false },
        { typeof(Automation), nameof(Automation.ModelResumeEligible), false },
        { typeof(DeviceSource), nameof(DeviceSource.OfflineByHost), false },
        { typeof(PluginRepositoryRelease), nameof(PluginRepositoryRelease.YankedForAllVersions), false },
        { typeof(LogicalDevice), nameof(LogicalDevice.ExcludeFromAverageTemperature), false },
        { typeof(SceneDeviceAction), nameof(SceneDeviceAction.Position), 0 },
    };

    [Theory]
    [MemberData(nameof(Defaults))]
    public void The_column_default_equals_the_clr_default_so_an_unset_value_and_the_store_default_agree(
        Type entity, string property, object expectedDefault)
    {
        using var context = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(ModelOnly).Options);

        var metadata = context.Model.FindEntityType(entity)!.FindProperty(property)!;

        metadata.GetDefaultValue().Should().Be(expectedDefault);
        metadata.Sentinel.Should().Be(expectedDefault);
    }
}
