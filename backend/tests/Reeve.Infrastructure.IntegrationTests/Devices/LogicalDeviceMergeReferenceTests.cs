using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.IntegrationTests.Helpers;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class LogicalDeviceMergeReferenceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 15, 12, 0, 0, TimeSpan.Zero);
    private const string OnValue = """{"kind":0,"boolValue":true}""";
    private const string OffValue = """{"kind":0,"boolValue":false}""";

    private readonly ICurrentUserAccessor currentUser = Substitute.For<ICurrentUserAccessor>();
    private readonly IAuthorizationService authorization = Substitute.For<IAuthorizationService>();

    public LogicalDeviceMergeReferenceTests()
    {
        currentUser.UserId.Returns(Guid.NewGuid());
        currentUser.Principal.Returns((ClaimsPrincipal?)null);
        authorization.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(call => Task.FromResult(new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)call[1], true, true, "RolePermissions", null)));
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(["devices.view", "devices.control", "devices.manage"]));
    }

    private LogicalDeviceService Service(ReeveDbContext db, ILogger<LogicalDeviceService>? logger = null)
    {
        var clock = new TestClock(Now);
        return new LogicalDeviceService(db, Substitute.For<IDeviceModelGate>(), Substitute.For<IDeviceModelJobSignal>(), clock,
            new NoOpLogicalDeviceRealtimeNotifier(), logger ?? NullLogger<LogicalDeviceService>.Instance, currentUser, authorization,
            Substitute.For<IDeviceModelAlerts>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), Substitute.For<ISourceRemovalNotifier>(), GateTestKit.Drafts(db), new FakeLiveDeviceStates(), new RecordingSourceSwitches(), new RecordingDefinitionAnnouncer(), PluginViews.Over(db), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.IDeviceViewerSnapshotProvider>());
    }

    private static (Guid Target, Guid Absorbed, Guid UserId) SeedPair(ReeveDbContext db)
    {
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var target = Guid.NewGuid();
        var absorbed = Guid.NewGuid();
        db.LogicalDevices.Add(new LogicalDevice(target, "Light", "Target", null, new DeviceSource(Guid.NewGuid(), $"t-{target:N}", "Light", "v1", Now), Now));
        db.LogicalDevices.Add(new LogicalDevice(absorbed, "Light", "Absorbed", null, new DeviceSource(Guid.NewGuid(), $"a-{absorbed:N}", "Light", "v1", Now), Now));
        return (target, absorbed, userId);
    }

    private static string DeviceWidget(Guid deviceId) => DeviceWidget(deviceId.ToString("D"));

    private static string DeviceWidget(string deviceId) =>
        $$$"""{"rootContainer":{"id":"r","widgets":[{"id":"w","type":"device","deviceId":"{{{deviceId}}}"}]}}""";

    [Fact]
    public async Task Merging_re_points_scene_actions_widgets_helpers_and_meters_at_the_target()
    {
        using var db = TestDbContextFactory.Create(nameof(Merging_re_points_scene_actions_widgets_helpers_and_meters_at_the_target));
        var (target, absorbed, userId) = SeedPair(db);
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, userId, Now);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, absorbed, "light.isOn", OnValue, Now));
        db.Scenes.Add(scene);
        var userDashboard = new UserDashboard(Guid.NewGuid(), userId, "Mine", DeviceWidget(absorbed), 0, Now);
        db.UserDashboards.Add(userDashboard);
        var sharedDashboard = new SharedDashboard(Guid.NewGuid(), "House", DeviceWidget(absorbed.ToString("D").ToUpperInvariant()), false, Now);
        db.SharedDashboards.Add(sharedDashboard);
        var helper = new Helper(Guid.NewGuid(), HelperType.Boolean, "night_mode", "Night mode", "false", "{}", absorbed, userId, Now.AddHours(-1));
        db.Helpers.Add(helper);
        var byId = db.AddExpressionHelper(userId,
            $"${{device.{absorbed:N}.light.isOn}} && ${{device.{target:N}.light.isOn}} && ${{helper.{helper.Id:N}}}", Now);
        var byName = db.AddExpressionHelper(userId, "${device.Absorbed.light.isOn}", Now);
        var meter = new UtilityMeter(Guid.NewGuid(), "Lamp energy", UtilityType.Electricity, absorbed, "energy.total", "kWh",
            MeasurementKind.CumulativeCounter, null, null, true, null, Now);
        db.UtilityMeters.Add(meter);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Service(db).MergeAsync(target, absorbed);
        db.ChangeTracker.Clear();

        await using (var fresh = await TestDbContextFactory.CreateAsync(nameof(Merging_re_points_scene_actions_widgets_helpers_and_meters_at_the_target),
                         ensureFresh: false, ensureCreated: false))
            (await fresh.Helpers.AsNoTracking().SingleAsync(item => item.Id == helper.Id)).AttachedToLogicalDeviceId.Should().Be(target,
                "the committed merge kept the moved helper");
        var actions = await db.SceneDeviceActions.AsNoTracking().Where(action => action.SceneId == scene.Id).ToListAsync();
        actions.Should().ContainSingle().Which.LogicalDeviceId.Should().Be(target);
        (await MissingReferenceReader.ForScenesAsync(db, actions, CancellationToken.None)).Should().BeEmpty();
        var dashboards = (await db.UserDashboards.AsNoTracking().Where(item => item.Id == userDashboard.Id).Select(item => new { item.Id, item.DefinitionJson }).ToListAsync())
            .Concat(await db.SharedDashboards.AsNoTracking().Where(item => item.Id == sharedDashboard.Id).Select(item => new { item.Id, item.DefinitionJson }).ToListAsync())
            .ToList();
        dashboards.Should().HaveCount(2);
        dashboards.Should().NotBeEmpty().And.OnlyContain(item => item.DefinitionJson.Contains(target.ToString("D"), StringComparison.OrdinalIgnoreCase));
        (await MissingReferenceReader.ForDashboardsAsync(db, dashboards.Select(item => (item.Id, (string?)item.DefinitionJson)), CancellationToken.None))
            .Should().BeEmpty();
        (await db.Helpers.AsNoTracking().SingleAsync(item => item.Id == helper.Id)).Should()
            .Match<Helper>(item => item.AttachedToLogicalDeviceId == target && item.UpdatedAtUtc >= Now);
        (await db.UtilityMeters.AsNoTracking().SingleAsync(item => item.Id == meter.Id)).SourceDeviceId.Should().Be(target);
        var moved = await db.ReadExpressionAsync(byId);
        moved.Body.Should().Be($"${{device.{target:N}.light.isOn}} && ${{device.{target:N}.light.isOn}} && ${{helper.{helper.Id:N}}}");
        moved.Keys.Should().BeEquivalentTo($"device:{target:N}:light:isOn", $"helper:{helper.Id:N}");
        var named = await db.ReadExpressionAsync(byName);
        named.Body.Should().Be("${device.Absorbed.light.isOn}");
        named.Keys.Should().Equal("device:Absorbed:light:isOn");
    }

    [Fact]
    public async Task On_a_collision_the_target_keeps_its_own_scene_action_and_helper()
    {
        using var db = TestDbContextFactory.Create(nameof(On_a_collision_the_target_keeps_its_own_scene_action_and_helper));
        var (target, absorbed, userId) = SeedPair(db);
        var shared = new Scene(Guid.NewGuid(), "Both", null, null, null, true, userId, Now);
        var targetAction = new SceneDeviceAction(Guid.NewGuid(), shared.Id, target, "light.isOn", OnValue, Now);
        shared.AddDeviceAction(targetAction);
        shared.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), shared.Id, absorbed, "light.isOn", OffValue, Now));
        var absorbedBrightness = new SceneDeviceAction(Guid.NewGuid(), shared.Id, absorbed, "light.brightness", """{"kind":1,"numberValue":40}""", Now);
        shared.AddDeviceAction(absorbedBrightness);
        var other = new Scene(Guid.NewGuid(), "Only absorbed", null, null, null, true, userId, Now);
        var otherAction = new SceneDeviceAction(Guid.NewGuid(), other.Id, absorbed, "light.isOn", OffValue, Now);
        other.AddDeviceAction(otherAction);
        db.Scenes.AddRange(shared, other);
        var targetHelper = new Helper(Guid.NewGuid(), HelperType.Boolean, "night_mode", "Night mode", "true", "{}", target, userId, Now);
        var absorbedHelper = new Helper(Guid.NewGuid(), HelperType.Boolean, "night_mode", "Night mode", "false", "{}", absorbed, userId, Now);
        db.Helpers.AddRange(targetHelper, absorbedHelper);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var logger = new RecordingLogger<LogicalDeviceService>();
        await Service(db, logger).MergeAsync(target, absorbed);
        db.ChangeTracker.Clear();

        logger.Information.Should().Contain(line => line.Contains("'night_mode'") && line.Contains(absorbedHelper.Id.ToString()));
        var sharedActions = await db.SceneDeviceActions.AsNoTracking().Where(action => action.SceneId == shared.Id).ToListAsync();
        sharedActions.Should().NotBeEmpty().And.OnlyContain(action => action.LogicalDeviceId == target);
        sharedActions.Select(action => action.Id).Should().BeEquivalentTo([targetAction.Id, absorbedBrightness.Id]);
        sharedActions.Single(action => action.Id == targetAction.Id).TargetValueJson.Should().Contain("true");
        (await db.SceneDeviceActions.AsNoTracking().SingleAsync(action => action.SceneId == other.Id)).Should()
            .Match<SceneDeviceAction>(action => action.Id == otherAction.Id && action.LogicalDeviceId == target);
        (await db.Helpers.AsNoTracking().Where(item => item.Name == "night_mode").Select(item => new { item.Id, item.AttachedToLogicalDeviceId }).ToListAsync())
            .Should().ContainSingle().Which.Should().Be(new { targetHelper.Id, AttachedToLogicalDeviceId = (Guid?)target });
    }

    private static string BlocksOn(Guid device) => $$$"""
        {"nodes":[{"id":"set","blockTypeId":"SetDeviceState","position":{"x":0,"y":0},"configuration":{"DeviceId":"{{{device}}}","CanonicalCapabilityKey":"light.isOn","Value":true}}],"edges":[]}
        """;

    [Fact]
    public async Task Merging_rewrites_a_workflow_draft_and_leaves_the_published_version_for_the_user_to_publish()
    {
        var name = nameof(Merging_rewrites_a_workflow_draft_and_leaves_the_published_version_for_the_user_to_publish);
        using var db = TestDbContextFactory.Create(name);
        var (target, absorbed, userId) = SeedPair(db);
        await db.SaveChangesAsync();
        var published = SeededWorkflow.WellFormed(BlocksOn(absorbed));
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Drafted", null, published, null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var draft = new ReeveWorkflow.Core.Model.WorkflowVersion(Guid.NewGuid(), workflow.Id, 2, SeededWorkflow.WellFormed(BlocksOn(absorbed)), null, null,
            userId, Now);
        db.WorkflowStore().WorkflowVersions.Add(draft);
        await db.WorkflowStore().SaveChangesAsync();
        workflow.SetDraftVersion(draft, Now);
        await db.WorkflowStore().SaveChangesAsync();
        db.ChangeTracker.Clear();
        db.WorkflowStore().ChangeTracker.Clear();

        await Service(db).MergeAsync(target, absorbed);

        await using var fresh = await TestDbContextFactory.CreateAsync(name, ensureFresh: false, ensureCreated: false);
        var stored = await fresh.WorkflowStore().Workflows.AsNoTracking().Include(item => item.DraftVersion).Include(item => item.CurrentVersion)
            .SingleAsync(item => item.Id == workflow.Id);
        stored.DraftVersion!.DefinitionJson.Should().Contain(target.ToString("D")).And.NotContain(absorbed.ToString("D"));
        stored.CurrentVersion!.DefinitionJson.Should().Contain(absorbed.ToString("D")).And.NotContain(target.ToString("D"));
    }

    [Fact]
    public async Task Merging_leaves_scenes_and_dashboards_that_never_named_the_absorbed_device_untouched()
    {
        using var db = TestDbContextFactory.Create(nameof(Merging_leaves_scenes_and_dashboards_that_never_named_the_absorbed_device_untouched));
        var (target, absorbed, userId) = SeedPair(db);
        var scene = new Scene(Guid.NewGuid(), "Target only", null, null, null, true, userId, Now);
        var action = new SceneDeviceAction(Guid.NewGuid(), scene.Id, target, "light.isOn", OnValue, Now);
        scene.AddDeviceAction(action);
        db.Scenes.Add(scene);
        var dashboard = new UserDashboard(Guid.NewGuid(), userId, "Target only", DeviceWidget(target), 0, Now);
        db.UserDashboards.Add(dashboard);
        await db.SaveChangesAsync();
        var before = await db.UserDashboards.AsNoTracking().Where(item => item.Id == dashboard.Id).Select(item => item.DefinitionJson).SingleAsync();
        db.ChangeTracker.Clear();

        await Service(db).MergeAsync(target, absorbed);
        db.ChangeTracker.Clear();

        var stored = await db.UserDashboards.AsNoTracking().SingleAsync(item => item.Id == dashboard.Id);
        (stored.DefinitionJson, stored.UpdatedAtUtc).Should().Be((before, Now));
        (await db.SceneDeviceActions.AsNoTracking().SingleAsync(item => item.SceneId == scene.Id)).Should()
            .Match<SceneDeviceAction>(item => item.Id == action.Id && item.LogicalDeviceId == target && item.TargetValueJson.Contains("true"));
    }

    [Fact]
    public async Task A_dashboard_saved_between_the_read_and_the_write_keeps_the_newer_save()
    {
        using var db = TestDbContextFactory.Create(nameof(A_dashboard_saved_between_the_read_and_the_write_keeps_the_newer_save));
        var (target, absorbed, userId) = SeedPair(db);
        var dashboard = new UserDashboard(Guid.NewGuid(), userId, "Mine", DeviceWidget(absorbed), 0, Now);
        db.UserDashboards.Add(dashboard);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var newerSave = DeviceWidget(absorbed).Replace("\"w\"", "\"w2\"", StringComparison.Ordinal);

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await DeviceReferenceMoves.RewriteDashboardsAsync(db, absorbed, json =>
            {
                db.UserDashboards.Where(item => item.Id == dashboard.Id).ExecuteUpdate(update => update.SetProperty(item => item.DefinitionJson, newerSave));
                return AutomationDeviceRewire.Rewrite(json, absorbed, target);
            }, Now.AddMinutes(1), CancellationToken.None);
            await transaction.CommitAsync();
        }

        var stored = await db.UserDashboards.AsNoTracking().SingleAsync(item => item.Id == dashboard.Id);
        stored.DefinitionJson.Should().Contain("w2").And.Contain(absorbed.ToString("D"));
        stored.UpdatedAtUtc.Should().Be(Now);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_merge_of_two_devices_that_each_feed_a_meter_from_one_property_is_refused_and_changes_nothing(bool absorbedMeterCounts)
    {
        using var db = TestDbContextFactory.Create($"{nameof(A_merge_of_two_devices_that_each_feed_a_meter_from_one_property_is_refused_and_changes_nothing)}-{absorbedMeterCounts}");
        var (target, absorbed, userId) = SeedPair(db);
        db.UtilityMeters.Add(new UtilityMeter(Guid.NewGuid(), "Target energy", UtilityType.Electricity, target, "energy.total", "kWh",
            MeasurementKind.CumulativeCounter, null, null, true, null, Now));
        db.UtilityMeters.Add(new UtilityMeter(Guid.NewGuid(), "Absorbed energy", UtilityType.Electricity, absorbed, "energy.total", "kWh",
            MeasurementKind.CumulativeCounter, null, null, absorbedMeterCounts, null, Now));
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, userId, Now);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, absorbed, "light.isOn", OnValue, Now));
        db.Scenes.Add(scene);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var merge = () => Service(db).MergeAsync(target, absorbed);

        (await merge.Should().ThrowAsync<LogicalDeviceMergeRejectedException>()).Which.Message.Should()
            .ContainAll("'Target energy'", "'Absorbed energy'", "'energy.total'");
        db.ChangeTracker.Clear();
        (await db.LogicalDevices.AsNoTracking().AnyAsync(device => device.Id == absorbed)).Should().BeTrue();
        (await db.SceneDeviceActions.AsNoTracking().SingleAsync(action => action.SceneId == scene.Id)).LogicalDeviceId.Should().Be(absorbed);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly List<string> information = [];

        public IReadOnlyList<string> Information
        {
            get
            {
                lock (information) return information.ToList();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Information) return;
            lock (information) information.Add(formatter(state, exception));
        }
    }
}
