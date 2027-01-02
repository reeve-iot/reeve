using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using Xunit;

namespace Reeve.Infrastructure.Tests.Changes;

public sealed class ChangeCatalogueTests
{
    private static readonly IModel[] Models = BuildModels();
    private static readonly Guid Row = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Before = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid After = Guid.Parse("00000000-0000-0000-0000-000000000003");

    public static TheoryData<Type, string[], ConfigGroup[]> Updates => new()
    {
        { typeof(LogicalDevice), ["FriendlyName"], [ConfigGroup.Devices] },
        { typeof(LogicalDevice), ["UpdatedAtUtc"], [] },
        { typeof(LogicalDevice), ["RoomId"], [ConfigGroup.Devices] },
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
        { typeof(Room), ["Name"], [ConfigGroup.Devices] },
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
        { typeof(AlertRow), ["OccurrenceCount"], [] },
        { typeof(DeviceCurrentState), ["TypedStateJson"], [] },
        { typeof(DeviceCurrentState), ["CapabilityDescriptorJson"], [ConfigGroup.Matter] },
        { typeof(RuntimeSettingsEntity), ["Value"], [ConfigGroup.Workloads] },
        { typeof(Workflow), ["CurrentVersionId"], [ConfigGroup.Workflows] },
        { typeof(Workflow), ["Revision"], [] },
    };

    public static TheoryData<Type, ConfigGroup[]> Deletions => new()
    {
        {
            typeof(LogicalDevice),
            [ConfigGroup.Devices, ConfigGroup.Access, ConfigGroup.Helpers, ConfigGroup.Matter, ConfigGroup.BabyMonitor]
        },
        { typeof(Scene), [ConfigGroup.Matter, ConfigGroup.Access] },
        { typeof(User), [ConfigGroup.Access, ConfigGroup.Geofences, ConfigGroup.Deliveries, ConfigGroup.BabyMonitor] },
        { typeof(Home), [ConfigGroup.Home, ConfigGroup.Devices] },
        { typeof(WorkflowVersion), [ConfigGroup.Workflows] },
    };

    public static TheoryData<Type, string, ChangeKind[]> AnnouncedColumns => new()
    {
        { typeof(LogicalDevice), "FriendlyName", [ChangeKind.Device] },
        { typeof(LogicalDevice), "UpdatedAtUtc", [] },
        { typeof(DeviceSource), "LastSeenAtUtc", [] },
        { typeof(DeviceSource), "Health", [ChangeKind.DeviceSource, ChangeKind.DeviceHealth] },
        { typeof(DeviceSource), "OfflineByHost", [ChangeKind.DeviceSource, ChangeKind.DeviceHealth] },
        { typeof(DeviceSource), "Priority", [ChangeKind.DeviceSource, ChangeKind.Device] },
        { typeof(LogicalDevice), "LastActiveSourceId", [ChangeKind.DeviceHealth] },
        { typeof(DeviceCurrentState), "TypedStateJson", [] },
        { typeof(DeviceCurrentState), "CapabilityDescriptorJson", [ChangeKind.DeviceSource] },
        { typeof(Helper), "ValueJson", [] },
        { typeof(Room), "SortOrder", [ChangeKind.Room] },
        { typeof(UserSession), "LastSeenAtUtc", [] },
        { typeof(AlertRow), "OccurrenceCount", [ChangeKind.Alert] },
        { typeof(AlertRow), "LastSeenAtUtc", [] },
    };

    [Theory]
    [MemberData(nameof(Updates))]
    public void An_update_belongs_to_the_groups_that_watch_one_of_its_properties(Type entity, string[] properties, ConfigGroup[] groups) =>
        Updated(entity, properties).Groups.Should().BeEquivalentTo(groups);

    [Theory]
    [MemberData(nameof(AnnouncedColumns))]
    public void An_update_announces_the_kinds_that_count_the_column(Type entity, string property, ChangeKind[] kinds) =>
        Updated(entity, [property]).Changes.Select(change => change.Kind).Should().BeEquivalentTo(kinds);

    [Theory]
    [MemberData(nameof(Deletions))]
    public void A_delete_reaches_the_groups_its_foreign_keys_change(Type entity, ConfigGroup[] groups) =>
        Deleted(entity).Groups.Should().BeEquivalentTo(groups);

    [Fact]
    public void A_group_names_the_entities_whose_rows_changed() =>
        Updated(typeof(Room), ["Name"]).EntitiesOf(ConfigGroup.Devices).Should().Equal(typeof(Room));

    [Fact]
    public void A_moved_source_names_both_owners_and_the_one_it_left()
    {
        var changes = new ChangeSet();
        ChangeCatalogue.Product.Modified(
            EntityOf(typeof(DeviceSource)),
            new HashSet<string> { nameof(DeviceSource.LogicalDeviceId) },
            property => [property == nameof(DeviceSource.LogicalDeviceId) ? After : Row],
            property => [property == nameof(DeviceSource.LogicalDeviceId) ? Before : Row],
            changes);

        changes.Changes.Should().BeEquivalentTo(
        [
            new Change(ChangeKind.DeviceSource, Row),
            new Change(ChangeKind.Device, Before),
            new Change(ChangeKind.Device, After),
            new Change(ChangeKind.LiveDevice, Before),
        ]);
    }

    [Fact]
    public void A_deleted_device_names_itself_and_what_hangs_on_its_id_as_removed()
    {
        var changes = Deleted(typeof(LogicalDevice)).Changes;

        changes.Should().Contain(
        [
            new Change(ChangeKind.Device, Row, Removed: true),
            new Change(ChangeKind.LiveDevice, Row, Removed: true),
            new Change(ChangeKind.DeviceFinding, Row, Removed: true),
            new Change(ChangeKind.DeviceSource, Removed: true),
        ]);
    }

    [Theory]
    [InlineData(typeof(LogicalDevice))]
    [InlineData(typeof(DeviceSource))]
    public void A_delete_is_no_change_of_health(Type entity) =>
        Deleted(entity).Changes.Should().NotContain(change => change.Kind == ChangeKind.DeviceHealth);

    [Fact]
    public void A_column_a_delete_only_clears_removes_nothing()
    {
        var changes = Deleted(typeof(Room)).Changes;

        changes.Should().Contain([new Change(ChangeKind.Room, Row, Removed: true), new Change(ChangeKind.Device)]);
        changes.Should().NotContain(change => change.Kind == ChangeKind.Device && change.Removed);
    }

    [Fact]
    public void A_new_row_belongs_to_every_group_of_its_entity()
    {
        var changes = Added(typeof(AutomationHold));

        changes.Groups.Should().BeEquivalentTo([ConfigGroup.Automations]);
        changes.Changes.Should().Equal(new Change(ChangeKind.Automation, Row));
    }

    [Fact]
    public void A_new_row_announces_no_internal_kind() =>
        Added(typeof(LogicalDevice)).Changes.Should().Equal(new Change(ChangeKind.Device, Row));

    [Fact]
    public void A_tracked_delete_gives_what_a_delete_of_its_entity_reaches()
    {
        using var db = new ReeveDbContext(Options<ReeveDbContext>().Options);
        var scene = new Scene(Row, "Evening", null, null, null, true, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.Attach(scene);
        db.Remove(scene);
        var tracked = new ChangeSet();

        ChangeCatalogue.Product.Collect(db.Entry(scene), tracked);

        tracked.Groups.Should().BeEquivalentTo(Deleted(typeof(Scene)).Groups);
        tracked.Changes.Should().BeEquivalentTo(Deleted(typeof(Scene)).Changes);
    }

    [Theory]
    [InlineData("matter-bridge", ConfigGroup.Matter)]
    [InlineData("oidc", ConfigGroup.SignIn)]
    [InlineData("mediaPlane", ConfigGroup.MediaPlane)]
    public void A_setting_a_group_reads_reloads_that_group_only(string integrationKey, ConfigGroup group) =>
        RewrittenSetting(integrationKey).Groups.Should().Equal(group);

    [Fact]
    public void A_stored_value_no_group_reads_reloads_none()
    {
        var changes = RewrittenSetting("acme-plugin");

        changes.Groups.Should().BeEmpty();
        changes.Changes.Should().ContainSingle().Which.Kind.Should().Be(ChangeKind.Setting);
    }

    [Fact]
    public void A_setting_written_without_its_row_reaches_every_group_that_reads_settings() =>
        Updated(typeof(IntegrationSetting), [nameof(IntegrationSetting.ValueJson)]).Groups.Should()
            .BeEquivalentTo([ConfigGroup.Matter, ConfigGroup.SignIn, ConfigGroup.MediaPlane]);

    private static ChangeSet RewrittenSetting(string integrationKey)
    {
        using var db = new ReeveDbContext(Options<ReeveDbContext>().Options);
        var setting = new IntegrationSetting(Row, integrationKey, "key", "1", DateTimeOffset.UnixEpoch);
        db.Attach(setting);
        db.Entry(setting).Property(row => row.ValueJson).CurrentValue = "2";
        var changes = new ChangeSet();
        ChangeCatalogue.Product.Collect(db.Entry(setting), changes);
        return changes;
    }

    private static ChangeSet Updated(Type entity, string[] properties)
    {
        var changes = new ChangeSet();
        ChangeCatalogue.Product.Modified(EntityOf(entity), properties.ToHashSet(), _ => [Row], _ => [Row], changes);
        return changes;
    }

    private static ChangeSet Deleted(Type entity)
    {
        var changes = new ChangeSet();
        ChangeCatalogue.Product.Deleted(EntityOf(entity), _ => [Row], changes);
        return changes;
    }

    private static ChangeSet Added(Type entity)
    {
        var changes = new ChangeSet();
        ChangeCatalogue.Product.Added(EntityOf(entity), _ => [Row], changes);
        return changes;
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
