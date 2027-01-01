using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using Xunit;

namespace Reeve.Infrastructure.Tests.Configuration.Watching;

public sealed class ConfigTablesTests
{
    private static readonly IModel[] Models = BuildModels();

    public static TheoryData<Type, string[], ConfigGroup[]> Updates => new()
    {
        { typeof(LogicalDevice), ["FriendlyName"], [ConfigGroup.Devices] },
        { typeof(LogicalDevice), ["UpdatedAtUtc"], [] },
        { typeof(LogicalDevice), ["RoomId"], [ConfigGroup.Devices, ConfigGroup.Matter] },
        { typeof(LogicalDevice), ["RetiredAtUtc"], [ConfigGroup.Devices, ConfigGroup.BabyMonitor] },
        { typeof(LogicalDevice), ["UpdatedAtUtc", "DeviceType"], [ConfigGroup.Devices] },
        { typeof(LogicalDevice), ["BasicTilePreferences"], [ConfigGroup.Devices] },
        { typeof(LogicalDevice), ["ExcludeFromAverageTemperature"], [ConfigGroup.Devices] },
        { typeof(LogicalDevice), ["ReplacedByDeviceId"], [ConfigGroup.Devices] },
        { typeof(UserPresenceDevice), ["DeviceKind"], [ConfigGroup.Access] },
        { typeof(UserPresenceDevice), ["ReporterLabel"], [ConfigGroup.Access] },
        { typeof(DeviceSource), ["Health", "LastSeenAtUtc"], [] },
        { typeof(DeviceSource), ["LogicalDeviceId"], [ConfigGroup.Devices, ConfigGroup.Matter] },
        { typeof(Room), ["SortOrder"], [] },
        { typeof(Room), ["Name"], [ConfigGroup.Devices, ConfigGroup.Matter] },
        { typeof(User), ["UserName"], [ConfigGroup.Access] },
        { typeof(User), ["DisplayName"], [ConfigGroup.Access, ConfigGroup.BabyMonitor] },
        { typeof(Role), ["Name"], [] },
        { typeof(IntegrationSetting), ["ValueJson"], [ConfigGroup.Matter, ConfigGroup.SignIn, ConfigGroup.MediaPlane] },
        { typeof(PluginPool), ["TokenHash"], [ConfigGroup.Plugins] },
        { typeof(PluginPool), ["RequiredProcesses"], [ConfigGroup.Deployments] },
        { typeof(PluginPool), ["IsDefault"], [] },
        { typeof(AutomationHold), ["Detail"], [] },
        { typeof(AlertRow), ["Message"], [ConfigGroup.Alerts] },
        { typeof(AlertRow), ["LastSeenAtUtc"], [] },
        { typeof(DeviceCurrentState), ["TypedStateJson"], [] },
        { typeof(DeviceCurrentState), ["CapabilityDescriptorJson"], [ConfigGroup.Matter] },
        { typeof(RuntimeSettingsEntity), ["Value"], [ConfigGroup.Workloads] },
        { typeof(Workflow), ["CurrentVersionId"], [ConfigGroup.Workflows, ConfigGroup.References] },
        { typeof(Workflow), ["Revision"], [] },
    };

    public static TheoryData<Type, ConfigGroup[]> Deletions => new()
    {
        {
            typeof(LogicalDevice),
            [ConfigGroup.Devices, ConfigGroup.Access, ConfigGroup.Helpers, ConfigGroup.References, ConfigGroup.Matter, ConfigGroup.BabyMonitor]
        },
        { typeof(Scene), [ConfigGroup.Matter, ConfigGroup.References, ConfigGroup.Access] },
        { typeof(User), [ConfigGroup.Access, ConfigGroup.Geofences, ConfigGroup.Deliveries, ConfigGroup.BabyMonitor] },
        { typeof(Home), [ConfigGroup.Home, ConfigGroup.Devices, ConfigGroup.Matter] },
        { typeof(WorkflowVersion), [ConfigGroup.Workflows, ConfigGroup.References] },
    };

    [Theory]
    [MemberData(nameof(Updates))]
    public void An_update_belongs_to_the_groups_that_watch_one_of_its_properties(Type entity, string[] properties, ConfigGroup[] groups) =>
        ConfigTables.OfUpdate(EntityOf(entity), properties.ToHashSet()).Distinct().Should().BeEquivalentTo(groups);

    [Theory]
    [MemberData(nameof(Deletions))]
    public void A_delete_reaches_the_groups_its_foreign_keys_change(Type entity, ConfigGroup[] groups) =>
        ConfigTables.OfDelete(EntityOf(entity)).Should().BeEquivalentTo(groups);

    [Fact]
    public void A_delete_of_a_row_nothing_depends_on_belongs_to_its_own_groups() =>
        ConfigTables.OfDelete(EntityOf(typeof(Geofence))).Should().Equal(ConfigGroup.Geofences);

    [Fact]
    public void A_new_row_belongs_to_every_group_of_its_entity() =>
        ConfigTables.OfRow(EntityOf(typeof(AutomationHold))).Should()
            .BeEquivalentTo([ConfigGroup.Automations, ConfigGroup.References]);

    [Fact]
    public void A_tracked_delete_gives_what_a_delete_of_its_entity_reaches()
    {
        using var db = new ReeveDbContext(Options<ReeveDbContext>().Options);
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.Attach(scene);
        db.Remove(scene);

        ConfigTables.GroupsOf(db.Entry(scene)).Should().BeEquivalentTo(ConfigTables.OfDelete(db.Entry(scene).Metadata));
    }

    private static IEntityType EntityOf(Type type) =>
        Models.Select(model => model.FindEntityType(type)).First(entity => entity is not null)!;

    private static IModel[] BuildModels()
    {
        using var db = new ReeveDbContext(Options<ReeveDbContext>().Options);
        using var workloads = new WorkloadsDbContext(Options<WorkloadsDbContext>().Options, new WorkloadsStoreOptions());
        using var workflows = new WorkflowDbContext(Options<WorkflowDbContext>().UseWorkflowPostgreSqlSchema().Options);
        return [db.Model, workloads.Model, workflows.Model];
    }

    private static DbContextOptionsBuilder<TContext> Options<TContext>()
        where TContext : DbContext =>
        new DbContextOptionsBuilder<TContext>().UseNpgsql("Host=unused").EnableServiceProviderCaching(false);
}
