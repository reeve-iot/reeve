using Reeve.Tests.Shared;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Scenes;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Scenes;
using Reeve.PluginAbstractions.Devices;
using K = Reeve.Contracts.Devices.Canonical;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class SceneServiceTests
{
    [Fact]
    public async Task GetScenesAsync_returns_all_scenes_ordered_by_name()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetScenesAsync_returns_all_scenes_ordered_by_name));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);

        var scene1 = new Scene(Guid.NewGuid(), "Zebra Scene", null, null, null, true, userId, clock.UtcNow);
        var scene2 = new Scene(Guid.NewGuid(), "Alpha Scene", null, null, null, true, userId, clock.UtcNow);
        dbContext.Scenes.AddRange(scene1, scene2);
        await dbContext.SaveChangesAsync();

        var result = await service.GetScenesAsync(userId);

        result.Should().HaveCount(2);
        result.First().Name.Should().Be("Alpha Scene");
        result.Last().Name.Should().Be("Zebra Scene");
    }

    [Fact]
    public async Task GetSceneAsync_throws_not_found_when_scene_does_not_exist()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetSceneAsync_throws_not_found_when_scene_does_not_exist));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);

        var action = async () => await service.GetSceneAsync(userId, Guid.NewGuid());

        await action.Should().ThrowAsync<SceneNotFoundException>();
    }

    [Fact]
    public async Task GetSceneAsync_returns_scene_with_actions()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetSceneAsync_returns_scene_with_actions));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var deviceId = Guid.NewGuid();

        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            "0xBBBB0001",
            "Living Room Light",
            "Light",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);

        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, userId, clock.UtcNow);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "light.isOn", """{"kind":0,"boolValue":true}""", clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var result = await service.GetSceneAsync(userId, scene.Id);

        result.Name.Should().Be("Evening");
        result.Actions.Should().ContainSingle(a => a.CapabilityKey == "light.isOn" && a.DeviceFriendlyName == "Living Room Light");
    }

    [Fact]
    public async Task GetSceneAsync_returns_action_value_in_wire_form_string_kind_and_key()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetSceneAsync_returns_action_value_in_wire_form_string_kind_and_key));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var deviceId = Guid.NewGuid();

        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, deviceId, "0xBBBB00F0", "Front Door", "Lock", null, DeviceAvailability.Online, clock.UtcNow);

        var scene = new Scene(Guid.NewGuid(), "Lockdown", null, null, null, true, userId, clock.UtcNow);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "light.isOn", """{"kind":0,"boolValue":true}""", clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "lock.lockState", """{"kind":1,"tokenValue":"locked"}""", clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var result = await service.GetSceneAsync(userId, scene.Id);

        var toggle = result.Actions.Single(a => a.CapabilityKey == "light.isOn");
        using (var doc = System.Text.Json.JsonDocument.Parse(toggle.TargetValueJson))
        {
            var root = doc.RootElement;
            root.GetProperty("kind").ValueKind.Should().Be(System.Text.Json.JsonValueKind.String, because: "the wire contract serialises CapabilityKind as its member name");
            root.GetProperty("kind").GetString().Should().Be("Toggle");
            root.GetProperty("key").GetString().Should().Be("light.isOn", because: "the editor requires a non-empty key even when storage omitted it");
            root.GetProperty("boolValue").GetBoolean().Should().BeTrue();
        }

        var enumAction = result.Actions.Single(a => a.CapabilityKey == "lock.lockState");
        using (var doc = System.Text.Json.JsonDocument.Parse(enumAction.TargetValueJson))
        {
            var root = doc.RootElement;
            root.GetProperty("kind").GetString().Should().Be("Enum");
            root.GetProperty("key").GetString().Should().Be("lock.lockState");
            root.GetProperty("tokenValue").GetString().Should().Be("locked");
        }
    }

    [Fact]
    public async Task GetSceneAsync_passes_non_canonical_action_value_through_verbatim()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetSceneAsync_passes_non_canonical_action_value_through_verbatim));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var deviceId = Guid.NewGuid();

        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, deviceId, "0xBBBB00F1", "Plain Switch", "Switch", null, DeviceAvailability.Online, clock.UtcNow);

        const string plainValue = "\"ON\"";
        var scene = new Scene(Guid.NewGuid(), "Plain", null, null, null, true, userId, clock.UtcNow);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "switch.plain", plainValue, clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var result = await service.GetSceneAsync(userId, scene.Id);

        result.Actions.Single().TargetValueJson.Should().Be(plainValue);
    }

    [Fact]
    public async Task CreateSceneAsync_persists_scene_with_actions_and_returns_response()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateSceneAsync_persists_scene_with_actions_and_returns_response));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var deviceId = Guid.NewGuid();

        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            "0xBBBB0002",
            "Bedroom Light",
            "Light",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var request = new CreateSceneRequest(
            "Good Night",
            "Dims everything",
            "moon",
            "#001122",
            true,
            [new CreateSceneDeviceActionRequest(deviceId, "light.brightness", """{"kind":2,"numberValue":30}""")]);

        var result = await service.CreateSceneAsync(userId, request);

        result.Name.Should().Be("Good Night");
        result.Description.Should().Be("Dims everything");
        result.IsEnabled.Should().BeTrue();
        result.Actions.Should().ContainSingle(a => a.DeviceId == deviceId && a.CapabilityKey == "light.brightness");
        var persisted = dbContext.SceneDeviceActions.AsNoTracking().Single(a => a.CapabilityKey == "light.brightness");
        var storedValue = System.Text.Json.JsonSerializer.Deserialize<K.DeviceCommandValue>(
            persisted.TargetValueJson, K.CapabilityDescriptorSerialization.Options);
        storedValue!.Key.Should().Be("light.brightness");
        storedValue.Kind.Should().Be(K.CapabilityKind.Number);
        storedValue.NumberValue.Should().Be(30);
        dbContext.Scenes.Should().ContainSingle(s => s.Name == "Good Night");

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e =>
                e.Action == "scene.created" &&
                e.EntityId == result.Id),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateSceneAsync_with_nonexistent_device_throws_ArgumentException()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateSceneAsync_with_nonexistent_device_throws_ArgumentException));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        await dbContext.SaveChangesAsync();

        var request = new CreateSceneRequest(
            "Bad Scene", null, null, null, true,
            [new CreateSceneDeviceActionRequest(Guid.NewGuid(), "light.brightness", """{"kind":2,"numberValue":30}""")]);

        var act = async () => await service.CreateSceneAsync(userId, request);

        await act.Should().ThrowAsync<ArgumentException>();
        dbContext.Scenes.Should().BeEmpty(because: "the scene must not be persisted when it references a missing device");
    }

    [Fact]
    public async Task UpdateSceneAsync_throws_not_found_when_scene_does_not_exist()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateSceneAsync_throws_not_found_when_scene_does_not_exist));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);

        var action = async () => await service.UpdateSceneAsync(
            userId,
            Guid.NewGuid(),
            new UpdateSceneRequest("Updated", null, null, null, true, [], BypassExecutorPermissions: false));

        await action.Should().ThrowAsync<SceneNotFoundException>();
    }

    [Fact]
    public async Task UpdateSceneAsync_updates_scene_properties()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateSceneAsync_updates_scene_properties));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);

        var scene = new Scene(Guid.NewGuid(), "Old Name", "Old desc", null, null, false, userId, clock.UtcNow);
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var updateRequest = new UpdateSceneRequest("New Name", "New desc", "sun", "#ffcc00", true, [], BypassExecutorPermissions: false);

        var result = await service.UpdateSceneAsync(userId, scene.Id, updateRequest);

        result.Name.Should().Be("New Name");
        result.Description.Should().Be("New desc");
        result.Icon.Should().Be("sun");
        result.Color.Should().Be("#ffcc00");
        result.IsEnabled.Should().BeTrue();
        result.Actions.Should().BeEmpty();

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e =>
                e.Action == "scene.updated" &&
                e.EntityId == scene.Id),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_scene_reads_back_its_actions_in_the_order_it_was_saved_with()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_scene_reads_back_its_actions_in_the_order_it_was_saved_with));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, Substitute.For<IDeviceService>(), Substitute.For<IAuditWriter>(), findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var devices = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        for (var i = 0; i < devices.Length; i++)
        {
            LogicalDeviceTestBuilder.AddLogicalDevice(
                dbContext, devices[i], $"0xBBBB0B0{i}", $"Lamp {i}", "Light", null, DeviceAvailability.Online, clock.UtcNow);
        }
        await dbContext.SaveChangesAsync();
        var actions = new[]
        {
            new CreateSceneDeviceActionRequest(devices[2], "light.brightness", """{"kind":2,"numberValue":20}"""),
            new CreateSceneDeviceActionRequest(devices[0], "light.isOn", """{"kind":0,"boolValue":true}"""),
            new CreateSceneDeviceActionRequest(devices[1], "light.brightness", """{"kind":2,"numberValue":40}"""),
            new CreateSceneDeviceActionRequest(devices[2], "light.isOn", """{"kind":0,"boolValue":true}"""),
            new CreateSceneDeviceActionRequest(devices[0], "light.brightness", """{"kind":2,"numberValue":60}"""),
            new CreateSceneDeviceActionRequest(devices[1], "light.isOn", """{"kind":0,"boolValue":false}"""),
        };
        var expected = actions.Select(action => (action.DeviceId, action.CapabilityKey)).ToArray();

        var created = await service.CreateSceneAsync(userId, new CreateSceneRequest("Ordered", null, null, null, true, actions));
        dbContext.ChangeTracker.Clear();
        var read = await service.GetSceneAsync(userId, created.Id);

        read.Actions.Select(action => (action.DeviceId, action.CapabilityKey)).Should().Equal(expected);

        await service.UpdateSceneAsync(userId, created.Id, new UpdateSceneRequest("Ordered", null, null, null, true, [.. Enumerable.Reverse(actions)], BypassExecutorPermissions: false));
        dbContext.ChangeTracker.Clear();
        var reordered = await service.GetSceneAsync(userId, created.Id);

        reordered.Actions.Select(action => (action.DeviceId, action.CapabilityKey)).Should().Equal(Enumerable.Reverse(expected));
    }

    [Fact]
    public async Task UpdateSceneAsync_with_nonempty_actions_replaces_them_without_concurrency_error()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateSceneAsync_with_nonempty_actions_replaces_them_without_concurrency_error));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, deviceId, "0xBBBB0A01", "Bedside Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow);
        await dbContext.SaveChangesAsync();

        var created = await service.CreateSceneAsync(userId, new CreateSceneRequest(
            "Evening", null, null, null, true,
            [new CreateSceneDeviceActionRequest(deviceId, "light.isOn", """{"kind":0,"boolValue":true}""")]));

        var updateRequest = new UpdateSceneRequest("Evening", "now two actions", null, null, true,
        [
            new CreateSceneDeviceActionRequest(deviceId, "light.isOn", """{"kind":0,"boolValue":false}"""),
            new CreateSceneDeviceActionRequest(deviceId, "light.brightness", """{"kind":2,"numberValue":40}"""),
        ], BypassExecutorPermissions: false);

        var result = await service.UpdateSceneAsync(userId, created.Id, updateRequest);

        result.Actions.Should().HaveCount(2);
        result.Actions.Should().Contain(a => a.CapabilityKey == "light.brightness");
        dbContext.SceneDeviceActions.AsNoTracking().Where(a => a.SceneId == created.Id).Should().HaveCount(2);
    }

    [Fact]
    public async Task DeleteSceneAsync_throws_not_found_when_scene_does_not_exist()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DeleteSceneAsync_throws_not_found_when_scene_does_not_exist));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);

        var action = async () => await service.DeleteSceneAsync(userId, Guid.NewGuid());

        await action.Should().ThrowAsync<SceneNotFoundException>();
    }

    [Fact]
    public async Task DeleteSceneAsync_removes_scene_from_database()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DeleteSceneAsync_removes_scene_from_database));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);

        var scene = new Scene(Guid.NewGuid(), "Temp Scene", null, null, null, true, userId, clock.UtcNow);
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        await service.DeleteSceneAsync(userId, scene.Id);

        dbContext.Scenes.Should().NotContain(s => s.Id == scene.Id);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e =>
                e.Action == "scene.deleted" &&
                e.EntityId == scene.Id),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetSceneEnabledAsync_enables_a_disabled_scene()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SetSceneEnabledAsync_enables_a_disabled_scene));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);

        var scene = new Scene(Guid.NewGuid(), "Disabled Scene", null, null, null, false, userId, clock.UtcNow);
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        await service.SetSceneEnabledAsync(userId, scene.Id, true);

        dbContext.Scenes.Single(s => s.Id == scene.Id).IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task SetSceneEnabledAsync_throws_not_found_when_scene_does_not_exist()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SetSceneEnabledAsync_throws_not_found_when_scene_does_not_exist));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);

        var action = async () => await service.SetSceneEnabledAsync(userId, Guid.NewGuid(), true);

        await action.Should().ThrowAsync<SceneNotFoundException>();
    }

    [Fact]
    public async Task ActivateSceneAsync_does_nothing_when_scene_is_disabled()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateSceneAsync_does_nothing_when_scene_is_disabled));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: SceneDispatchScopes.Over(deviceService, Substitute.For<Reeve.Application.Devices.IPrivilegedDeviceCommandDispatcher>(), Substitute.For<Reeve.Application.Devices.ICommandAssignmentPreflight>()));
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var deviceId = Guid.NewGuid();

        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            "0xBBBB0005",
            "Porch Light",
            "Light",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);

        var scene = new Scene(Guid.NewGuid(), "Disabled Scene", null, null, null, false, userId, clock.UtcNow, bypassExecutorPermissions: false);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "light.isOn", """{"kind":0,"boolValue":true}""", clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        await service.ActivateSceneAsync(userId, scene.Id);

        await deviceService.DidNotReceive().SendCanonicalCommandAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Reeve.Contracts.Devices.Canonical.CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ActivateSceneAsync_throws_not_found_when_scene_does_not_exist()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateSceneAsync_throws_not_found_when_scene_does_not_exist));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);

        var action = async () => await service.ActivateSceneAsync(userId, Guid.NewGuid());

        await action.Should().ThrowAsync<SceneNotFoundException>();
    }

    [Fact]
    public async Task ActivateSceneAsync_sends_commands_to_all_devices_when_scene_is_enabled()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateSceneAsync_sends_commands_to_all_devices_when_scene_is_enabled));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = SceneDispatchScopes.DeliveringDeviceService();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: SceneDispatchScopes.Over(deviceService, Substitute.For<Reeve.Application.Devices.IPrivilegedDeviceCommandDispatcher>(), Substitute.For<Reeve.Application.Devices.ICommandAssignmentPreflight>()));
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var deviceId1 = Guid.NewGuid();
        var deviceId2 = Guid.NewGuid();

        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId1,
            "0xBBBB0006",
            "Lamp 1",
            "Light",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId2,
            "0xBBBB0007",
            "Lamp 2",
            "Light",
            null,
            DeviceAvailability.Online,
            clock.UtcNow);

        var scene = new Scene(Guid.NewGuid(), "Party Mode", null, null, null, true, userId, clock.UtcNow, bypassExecutorPermissions: false);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId1, "light.isOn", """{"kind":0,"boolValue":true}""", clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId2, "light.brightness", """{"kind":2,"numberValue":60}""", clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        await service.ActivateSceneAsync(userId, scene.Id);

        await deviceService.Received(1).SendCanonicalCommandAsync(
            userId, deviceId1,
            Arg.Is<Reeve.Contracts.Devices.Canonical.CanonicalDeviceCommandRequest>(r =>
                r.Values.Count == 1 && r.Values[0].Key == "light.isOn"
                && r.Values[0].Kind == Reeve.Contracts.Devices.Canonical.CapabilityKind.Toggle
                && r.Values[0].BoolValue == true),
            Arg.Any<CancellationToken>());
        await deviceService.Received(1).SendCanonicalCommandAsync(
            userId, deviceId2,
            Arg.Is<Reeve.Contracts.Devices.Canonical.CanonicalDeviceCommandRequest>(r =>
                r.Values.Count == 1 && r.Values[0].Key == "light.brightness"
                && r.Values[0].Kind == Reeve.Contracts.Devices.Canonical.CapabilityKind.Number
                && r.Values[0].NumberValue == 60),
            Arg.Any<CancellationToken>());
        dbContext.Scenes.Single(s => s.Id == scene.Id).LastActivatedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task GenerateSceneDefinitionFromCurrentStateAsync_throws_argument_exception_when_device_ids_empty()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GenerateSceneDefinitionFromCurrentStateAsync_throws_argument_exception_when_device_ids_empty));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();

        var action = async () => await service.GenerateSceneDefinitionFromCurrentStateAsync(
            userId, new SceneDefinitionRequest([]));

        await action.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task GenerateSceneDefinitionFromCurrentStateAsync_snapshots_canonical_values_for_three_devices()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GenerateSceneDefinitionFromCurrentStateAsync_snapshots_canonical_values_for_three_devices));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();

        var device1Id = Guid.NewGuid();
        var device2Id = Guid.NewGuid();
        var device3Id = Guid.NewGuid();

        deviceService.GetTypedDeviceAsync(userId, device1Id, Arg.Any<CancellationToken>())
            .Returns(MakeCanonicalDevice(device1Id, K.DeviceType.Light,
                [Cap("light.isOn", K.CapabilityKind.Toggle), Cap("light.brightness", K.CapabilityKind.Number)],
                new()
                {
                    ["light.isOn"] = new K.CanonicalCapabilityStateValue(K.CapabilityKind.Toggle, Toggle: true),
                    ["light.brightness"] = new K.CanonicalCapabilityStateValue(K.CapabilityKind.Number, Number: 80),
                }));

        deviceService.GetTypedDeviceAsync(userId, device2Id, Arg.Any<CancellationToken>())
            .Returns(MakeCanonicalDevice(device2Id, K.DeviceType.Lock,
                [Cap("lock.lockState", K.CapabilityKind.Enum)],
                new() { ["lock.lockState"] = new K.CanonicalCapabilityStateValue(K.CapabilityKind.Enum, Text: "locked") }));

        deviceService.GetTypedDeviceAsync(userId, device3Id, Arg.Any<CancellationToken>())
            .Returns(MakeCanonicalDevice(device3Id, K.DeviceType.Climate,
                [Cap("climate.targetTemperature", K.CapabilityKind.Number)],
                new() { ["climate.targetTemperature"] = new K.CanonicalCapabilityStateValue(K.CapabilityKind.Number, Number: 22) }));

        var result = await service.GenerateSceneDefinitionFromCurrentStateAsync(
            userId, new SceneDefinitionRequest([device1Id, device2Id, device3Id]));

        result.Actions.Should().HaveCount(4);
        result.Actions.Should().Contain(a => a.DeviceId == device1Id && a.CapabilityKey == "light.isOn" && a.TargetValueJson.Contains("\"boolValue\":true"));
        result.Actions.Should().Contain(a => a.DeviceId == device1Id && a.CapabilityKey == "light.brightness" && a.TargetValueJson.Contains("\"numberValue\":80"));
        result.Actions.Should().Contain(a => a.DeviceId == device2Id && a.CapabilityKey == "lock.lockState" && a.TargetValueJson.Contains("\"tokenValue\":\"locked\""));
        result.Actions.Should().Contain(a => a.DeviceId == device3Id && a.CapabilityKey == "climate.targetTemperature" && a.TargetValueJson.Contains("\"numberValue\":22"));

        foreach (var a in result.Actions)
        {
            var value = System.Text.Json.JsonSerializer.Deserialize<K.DeviceCommandValue>(
                a.TargetValueJson, K.CapabilityDescriptorSerialization.Options);
            value!.Key.Should().Be(a.CapabilityKey);
        }
    }

    [Fact]
    public async Task GenerateSceneDefinitionFromCurrentStateAsync_skips_inaccessible_devices()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GenerateSceneDefinitionFromCurrentStateAsync_skips_inaccessible_devices));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();

        var accessibleId = Guid.NewGuid();
        var deniedId = Guid.NewGuid();
        var notFoundId = Guid.NewGuid();

        deviceService.GetTypedDeviceAsync(userId, accessibleId, Arg.Any<CancellationToken>())
            .Returns(MakeCanonicalDevice(accessibleId, K.DeviceType.Light,
                [Cap("light.isOn", K.CapabilityKind.Toggle)],
                new() { ["light.isOn"] = new K.CanonicalCapabilityStateValue(K.CapabilityKind.Toggle, Toggle: true) }));

        deviceService.GetTypedDeviceAsync(userId, deniedId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Reeve.Contracts.TypedDeviceDetailResponse>(
                new Reeve.Application.Devices.DeviceAccessDeniedException(deniedId)));

        deviceService.GetTypedDeviceAsync(userId, notFoundId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Reeve.Contracts.TypedDeviceDetailResponse>(
                new Reeve.Application.Devices.DeviceNotFoundException(notFoundId)));

        var result = await service.GenerateSceneDefinitionFromCurrentStateAsync(
            userId, new SceneDefinitionRequest([accessibleId, deniedId, notFoundId]));

        result.Actions.Should().ContainSingle(a => a.DeviceId == accessibleId && a.CapabilityKey == "light.isOn");
    }

    [Fact]
    public async Task GenerateSceneDefinitionFromCurrentStateAsync_skips_non_controllable_capabilities()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GenerateSceneDefinitionFromCurrentStateAsync_skips_non_controllable_capabilities));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();

        var deviceId = Guid.NewGuid();
        deviceService.GetTypedDeviceAsync(userId, deviceId, Arg.Any<CancellationToken>())
            .Returns(MakeCanonicalDevice(deviceId, K.DeviceType.Climate,
                [Cap("climate.targetTemperature", K.CapabilityKind.Number), Cap("climate.currentTemperature", K.CapabilityKind.Number, controllable: false)],
                new()
                {
                    ["climate.targetTemperature"] = new K.CanonicalCapabilityStateValue(K.CapabilityKind.Number, Number: 21),
                    ["climate.currentTemperature"] = new K.CanonicalCapabilityStateValue(K.CapabilityKind.Number, Number: 19.5),
                }));

        var result = await service.GenerateSceneDefinitionFromCurrentStateAsync(
            userId, new SceneDefinitionRequest([deviceId]));

        result.Actions.Should().ContainSingle(a => a.CapabilityKey == "climate.targetTemperature");
        result.Actions.Should().NotContain(a => a.CapabilityKey == "climate.currentTemperature");
    }

    [Fact]
    public async Task GenerateSceneDefinitionFromCurrentStateAsync_returns_empty_when_device_has_no_canonical_state()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GenerateSceneDefinitionFromCurrentStateAsync_returns_empty_when_device_has_no_canonical_state));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();

        var deviceId = Guid.NewGuid();
        deviceService.GetTypedDeviceAsync(userId, deviceId, Arg.Any<CancellationToken>())
            .Returns(MakeCanonicalDevice(deviceId, K.DeviceType.Light,
                [Cap("light.brightness", K.CapabilityKind.Number)],
                new() { ["light.brightness"] = null }));

        var result = await service.GenerateSceneDefinitionFromCurrentStateAsync(
            userId, new SceneDefinitionRequest([deviceId]));

        result.Actions.Should().BeEmpty();
    }

    [Fact]
    public async Task GenerateSceneDefinitionFromCurrentStateAsync_captures_each_gang_of_a_multi_gang_outlet()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GenerateSceneDefinitionFromCurrentStateAsync_captures_each_gang_of_a_multi_gang_outlet));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();

        var deviceId = Guid.NewGuid();
        deviceService.GetTypedDeviceAsync(userId, deviceId, Arg.Any<CancellationToken>())
            .Returns(MakeCanonicalDevice(deviceId, K.DeviceType.Outlet,
                [Cap("outlet.channels", K.CapabilityKind.Channel) with { Channels = [new K.ChannelDeclaration(1, "one", "One"), new K.ChannelDeclaration(2, "two", "Two")] }, Cap("outlet.powerOnBehavior", K.CapabilityKind.Enum)],
                new()
                {
                    ["outlet.channels"] = null,
                    ["outlet.channels[1].isOn"] = new K.CanonicalCapabilityStateValue(K.CapabilityKind.Toggle, Toggle: true),
                    ["outlet.channels[2].isOn"] = new K.CanonicalCapabilityStateValue(K.CapabilityKind.Toggle, Toggle: false),
                    ["outlet.powerOnBehavior"] = new K.CanonicalCapabilityStateValue(K.CapabilityKind.Enum, Text: "previous"),
                }));

        var result = await service.GenerateSceneDefinitionFromCurrentStateAsync(
            userId, new SceneDefinitionRequest([deviceId]));

        result.Actions.Should().Contain(a => a.CapabilityKey == "outlet.channels[1].isOn" && a.TargetValueJson.Contains("\"boolValue\":true"));
        result.Actions.Should().Contain(a => a.CapabilityKey == "outlet.channels[2].isOn" && a.TargetValueJson.Contains("\"boolValue\":false"));
        result.Actions.Should().NotContain(a => a.CapabilityKey == "outlet.powerOnBehavior");
        result.Actions.Should().NotContain(a => a.CapabilityKey == "outlet.channels");
        result.Actions.Should().HaveCount(2);
    }

    private static K.CapabilityAvailability Cap(string key, K.CapabilityKind kind, bool controllable = true) =>
        new(key, kind, controllable, key);

    private static Reeve.Contracts.TypedDeviceDetailResponse MakeCanonicalDevice(
        Guid id,
        K.DeviceType deviceType,
        IReadOnlyList<K.CapabilityAvailability> capabilities,
        Dictionary<string, K.CanonicalCapabilityStateValue?> canonicalState)
    {
        var access = new Reeve.Contracts.EffectiveDeviceAccessResponse(id, true, true, "rbac", null);
        return new Reeve.Contracts.TypedDeviceDetailResponse(
            id, "src-id", "Test Device", deviceType.ToString(), "Online",
            null, null, null, null, null,
            null, null, "Fresh",
            null, true, [],
            access, [], [],
            AvailabilityDescriptor: new K.CapabilityAvailabilityDescriptor(deviceType, capabilities),
            CanonicalState: canonicalState);
    }

    [Fact]
    public async Task The_sdk_facade_lists_only_enabled_scenes_as_records_ordered_by_name()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(The_sdk_facade_lists_only_enabled_scenes_as_records_ordered_by_name));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, Substitute.For<IDeviceService>(), Substitute.For<IAuditWriter>(), findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        Reeve.PluginAbstractions.Automations.ISceneService sdk = service;
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var zebra = new Scene(Guid.NewGuid(), "Zebra", "last", null, null, true, userId, clock.UtcNow);
        var alpha = new Scene(Guid.NewGuid(), "Alpha", "first", null, null, true, userId, clock.UtcNow);
        var off = new Scene(Guid.NewGuid(), "Disabled", null, null, null, false, userId, clock.UtcNow);
        dbContext.Scenes.AddRange(zebra, alpha, off);
        await dbContext.SaveChangesAsync();

        var scenes = await sdk.GetScenesAsync();

        scenes.Select(scene => scene.Name).Should().Equal("Alpha", "Zebra");
        scenes.First().Id.Should().Be(alpha.Id);
        scenes.First().Description.Should().Be("first");
        scenes.Should().OnlyContain(scene => scene.IsEnabled);
    }

    [Fact]
    public async Task The_sdk_facade_activates_an_enabled_scene_as_its_creator_and_refuses_an_unknown_one()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(The_sdk_facade_activates_an_enabled_scene_as_its_creator_and_refuses_an_unknown_one));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: SceneDispatchScopes.Over(deviceService, Substitute.For<Reeve.Application.Devices.IPrivilegedDeviceCommandDispatcher>(), Substitute.For<Reeve.Application.Devices.ICommandAssignmentPreflight>()));
        Reeve.PluginAbstractions.Automations.ISceneService sdk = service;
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, userId, clock.UtcNow);
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        await sdk.ActivateSceneAsync(scene.Id);
        var unknown = () => sdk.ActivateSceneAsync(Guid.NewGuid());

        (await dbContext.Scenes.AsNoTracking().SingleAsync(item => item.Id == scene.Id)).LastActivatedAtUtc.Should().Be(clock.UtcNow);
        await unknown.Should().ThrowAsync<SceneNotFoundException>();
    }
}
