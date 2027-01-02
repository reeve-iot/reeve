using Reeve.Tests.Shared;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Scenes;
using Reeve.PluginAbstractions.Devices;

using Reeve.Infrastructure.Devices;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class SceneRemovedDeviceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    private static SceneService Service(Persistence.ReeveDbContext db) =>
        new(db, StoredViews.Devices(db), StoredViews.HeldObjects(db), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), new TestClock(Now), Substitute.For<IDeviceService>(), Substitute.For<IAuditWriter>(),
            findings: Substitute.For<IObjectFindings>(), modelFindingQuery: Substitute.For<IDeviceModelFindingQuery>(),
            scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());

    private static async Task<(Guid SceneId, Guid KeptDevice, Guid RemovedDevice)> SceneWithOneRemovedDeviceAsync(Persistence.ReeveDbContext db)
    {
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var kept = Guid.NewGuid();
        var removed = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, kept, "0xCCCC0001", "Kept Light", "Light", null, DeviceAvailability.Online, Now);
        LogicalDeviceTestBuilder.AddLogicalDevice(db, removed, "0xCCCC0002", "Removed Light", "Light", null, DeviceAvailability.Online, Now);
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, userId, Now);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, kept, "light.isOn", """{"kind":0,"boolValue":true}""", Now));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, removed, "light.isOn", """{"kind":0,"boolValue":true}""", Now));
        db.Scenes.Add(scene);
        await db.SaveChangesAsync();

        await db.LogicalDevices.Where(device => device.Id == removed).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
        return (scene.Id, kept, removed);
    }

    [Fact]
    public async Task Deleting_a_device_keeps_the_action_and_the_scene_reports_it_missing()
    {
        using var db = TestDbContextFactory.Create(nameof(Deleting_a_device_keeps_the_action_and_the_scene_reports_it_missing));
        var (sceneId, kept, removed) = await SceneWithOneRemovedDeviceAsync(db);
        var service = Service(db);

        var detail = await service.GetSceneAsync(Guid.Empty, sceneId);
        var summary = (await service.GetScenesAsync(Guid.Empty)).Single(item => item.Id == sceneId);

        detail.Actions.Should().HaveCount(2);
        detail.Actions.Single(action => action.DeviceId == removed).DeviceMissing.Should().BeTrue();
        detail.Actions.Single(action => action.DeviceId == kept).DeviceMissing.Should().BeFalse();
        summary.ActionCount.Should().Be(2);
        summary.MissingDeviceActionCount.Should().Be(1);
        summary.DeviceIds.Should().BeEquivalentTo([kept, removed]);
    }

    [Fact]
    public async Task The_shared_device_delete_path_keeps_a_tracked_scene_action()
    {
        using var db = TestDbContextFactory.Create(nameof(The_shared_device_delete_path_keeps_a_tracked_scene_action));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, deviceId, "0xCCCC0003", "Lamp", "Light", null, DeviceAvailability.Online, Now);
        var scene = new Scene(Guid.NewGuid(), "Reading", null, null, null, true, userId, Now);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "light.isOn", """{"kind":0,"boolValue":true}""", Now));
        db.Scenes.Add(scene);
        await db.SaveChangesAsync();

        var device = await db.LogicalDevices.SingleAsync(row => row.Id == deviceId);
        await LogicalDeviceRemoval.RemoveRowsAsync(db, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), device, CancellationToken.None);
        db.ChangeTracker.Clear();

        (await db.SceneDeviceActions.AsNoTracking().SingleAsync(action => action.SceneId == scene.Id)).LogicalDeviceId.Should().Be(deviceId);
        (await Service(db).GetSceneAsync(Guid.Empty, scene.Id)).Actions.Should().ContainSingle().Which.DeviceMissing.Should().BeTrue();
    }

    [Fact]
    public async Task Saving_the_scene_keeps_an_action_it_already_held_on_a_removed_device_but_refuses_a_new_one()
    {
        using var db = TestDbContextFactory.Create(nameof(Saving_the_scene_keeps_an_action_it_already_held_on_a_removed_device_but_refuses_a_new_one));
        var (sceneId, kept, removed) = await SceneWithOneRemovedDeviceAsync(db);
        var service = Service(db);
        var current = await service.GetSceneAsync(Guid.Empty, sceneId);
        var actions = current.Actions.Select(action => new CreateSceneDeviceActionRequest(action.DeviceId, action.CapabilityKey, action.TargetValueJson)).ToArray();

        var saved = await service.UpdateSceneAsync(Guid.Empty, sceneId, new UpdateSceneRequest("Evening renamed", null, null, null, true, actions, BypassExecutorPermissions: false));
        var unknown = () => service.UpdateSceneAsync(Guid.Empty, sceneId, new UpdateSceneRequest("Evening", null, null, null, true,
            [.. actions, new CreateSceneDeviceActionRequest(Guid.NewGuid(), "light.isOn", """{"kind":"Toggle","boolValue":true}""")], BypassExecutorPermissions: false));

        saved.Actions.Should().HaveCount(2);
        saved.Actions.Single(action => action.DeviceId == removed).DeviceMissing.Should().BeTrue();
        saved.Actions.Should().Contain(action => action.DeviceId == kept);
        await unknown.Should().ThrowAsync<ArgumentException>();
    }
}
