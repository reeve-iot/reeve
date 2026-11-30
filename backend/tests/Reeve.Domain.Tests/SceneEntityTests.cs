using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class SceneEntityTests
{
    [Fact]
    public void Scene_constructor_rejects_empty_id()
    {
        var action = () => new Scene(Guid.Empty, "My Scene", null, null, null, true, Guid.NewGuid(), DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void Scene_constructor_rejects_empty_createdByUserId()
    {
        var action = () => new Scene(Guid.NewGuid(), "My Scene", null, null, null, true, Guid.Empty, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("createdByUserId");
    }

    [Fact]
    public void Scene_constructor_rejects_blank_name()
    {
        var action = () => new Scene(Guid.NewGuid(), "   ", null, null, null, true, Guid.NewGuid(), DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    public void Scene_constructor_sets_properties()
    {
        var id = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var scene = new Scene(id, " Living Room ", " nice scene ", " bulb ", " blue ", true, userId, now);

        scene.Id.Should().Be(id);
        scene.Name.Should().Be("Living Room");
        scene.Description.Should().Be("nice scene");
        scene.Icon.Should().Be("bulb");
        scene.Color.Should().Be("blue");
        scene.IsEnabled.Should().BeTrue();
        scene.CreatedByUserId.Should().Be(userId);
        scene.CreatedAtUtc.Should().Be(now);
        scene.UpdatedAtUtc.Should().Be(now);
        scene.LastActivatedAtUtc.Should().BeNull();
        scene.DeviceActions.Should().BeEmpty();
    }

    [Fact]
    public void Scene_constructor_normalizes_optional_fields_to_null()
    {
        var scene = new Scene(Guid.NewGuid(), "Scene", "  ", "  ", "  ", false, Guid.NewGuid(), DateTimeOffset.UtcNow);

        scene.Description.Should().BeNull();
        scene.Icon.Should().BeNull();
        scene.Color.Should().BeNull();
    }

    [Fact]
    public void Scene_Update_changes_fields()
    {
        var now = DateTimeOffset.UtcNow;
        var scene = new Scene(Guid.NewGuid(), "Old Name", null, null, null, true, Guid.NewGuid(), now);
        var updateTime = now.AddMinutes(5);

        scene.Update(" New Name ", " desc ", " icon ", " red ", updateTime);

        scene.Name.Should().Be("New Name");
        scene.Description.Should().Be("desc");
        scene.Icon.Should().Be("icon");
        scene.Color.Should().Be("red");
        scene.UpdatedAtUtc.Should().Be(updateTime);
    }

    [Fact]
    public void Scene_Update_rejects_blank_name()
    {
        var scene = new Scene(Guid.NewGuid(), "Name", null, null, null, true, Guid.NewGuid(), DateTimeOffset.UtcNow);

        var action = () => scene.Update("  ", null, null, null, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    public void Scene_SetEnabled_toggles_state()
    {
        var now = DateTimeOffset.UtcNow;
        var scene = new Scene(Guid.NewGuid(), "Scene", null, null, null, true, Guid.NewGuid(), now);
        var updateTime = now.AddMinutes(1);

        scene.SetEnabled(false, updateTime);

        scene.IsEnabled.Should().BeFalse();
        scene.UpdatedAtUtc.Should().Be(updateTime);
    }

    [Fact]
    public void Scene_MarkActivated_sets_timestamp()
    {
        var scene = new Scene(Guid.NewGuid(), "Scene", null, null, null, true, Guid.NewGuid(), DateTimeOffset.UtcNow);
        var activatedAt = DateTimeOffset.UtcNow.AddMinutes(1);

        scene.MarkActivated(activatedAt);

        scene.LastActivatedAtUtc.Should().Be(activatedAt);
    }

    [Fact]
    public void Scene_AddDeviceAction_adds_action_with_matching_sceneId()
    {
        var sceneId = Guid.NewGuid();
        var scene = new Scene(sceneId, "Scene", null, null, null, true, Guid.NewGuid(), DateTimeOffset.UtcNow);
        var action = new SceneDeviceAction(Guid.NewGuid(), sceneId, Guid.NewGuid(), "state", "{}", DateTimeOffset.UtcNow);

        scene.AddDeviceAction(action);

        scene.DeviceActions.Should().ContainSingle().Which.Should().Be(action);
    }

    [Fact]
    public void Scene_AddDeviceAction_throws_when_action_belongs_to_different_scene()
    {
        var scene = new Scene(Guid.NewGuid(), "Scene", null, null, null, true, Guid.NewGuid(), DateTimeOffset.UtcNow);
        var action = new SceneDeviceAction(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "state", "{}", DateTimeOffset.UtcNow);

        var act = () => scene.AddDeviceAction(action);

        act.Should().Throw<ArgumentException>().WithParameterName("action");
    }

    [Fact]
    public void Scene_RemoveDeviceAction_removes_matching_action()
    {
        var sceneId = Guid.NewGuid();
        var scene = new Scene(sceneId, "Scene", null, null, null, true, Guid.NewGuid(), DateTimeOffset.UtcNow);
        var actionId = Guid.NewGuid();
        var action = new SceneDeviceAction(actionId, sceneId, Guid.NewGuid(), "state", "{}", DateTimeOffset.UtcNow);
        scene.AddDeviceAction(action);

        scene.RemoveDeviceAction(actionId);

        scene.DeviceActions.Should().BeEmpty();
    }

    [Fact]
    public void Scene_ClearDeviceActions_removes_all_actions()
    {
        var sceneId = Guid.NewGuid();
        var scene = new Scene(sceneId, "Scene", null, null, null, true, Guid.NewGuid(), DateTimeOffset.UtcNow);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), sceneId, Guid.NewGuid(), "state", "{}", DateTimeOffset.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), sceneId, Guid.NewGuid(), "brightness", "{}", DateTimeOffset.UtcNow));

        scene.ClearDeviceActions();

        scene.DeviceActions.Should().BeEmpty();
    }

    [Fact]
    public void Scene_lists_its_actions_in_the_order_they_were_added_whatever_their_ids()
    {
        var sceneId = Guid.NewGuid();
        var scene = new Scene(sceneId, "Scene", null, null, null, true, Guid.NewGuid(), DateTimeOffset.UtcNow);
        var deviceId = Guid.NewGuid();
        var keys = new[] { "light.isOn", "light.brightness", "light.colorTemperature", "light.color" };
        for (var i = 0; i < keys.Length; i++)
        {
            scene.AddDeviceAction(new SceneDeviceAction(new Guid($"{9 - i:D8}-0000-0000-0000-000000000000"), sceneId, deviceId, keys[i], "{}", DateTimeOffset.UtcNow));
        }

        scene.RemoveDeviceAction(scene.OrderedDeviceActions[1].Id);
        scene.AddDeviceAction(new SceneDeviceAction(new Guid("00000000-0000-0000-0000-000000000001"), sceneId, deviceId, "light.effect", "{}", DateTimeOffset.UtcNow));

        scene.OrderedDeviceActions.Select(action => action.CapabilityKey).Should().Equal(
            "light.isOn", "light.colorTemperature", "light.color", "light.effect");
    }

    [Fact]
    public void Scene_restarts_its_order_after_the_actions_are_cleared()
    {
        var sceneId = Guid.NewGuid();
        var scene = new Scene(sceneId, "Scene", null, null, null, true, Guid.NewGuid(), DateTimeOffset.UtcNow);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), sceneId, Guid.NewGuid(), "light.isOn", "{}", DateTimeOffset.UtcNow));
        scene.ClearDeviceActions();

        scene.AddDeviceAction(new SceneDeviceAction(new Guid("00000000-0000-0000-0000-000000000009"), sceneId, Guid.NewGuid(), "light.brightness", "{}", DateTimeOffset.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(new Guid("00000000-0000-0000-0000-000000000001"), sceneId, Guid.NewGuid(), "light.isOn", "{}", DateTimeOffset.UtcNow));

        scene.OrderedDeviceActions.Select(action => action.CapabilityKey).Should().Equal("light.brightness", "light.isOn");
    }

    [Fact]
    public void SceneDeviceAction_constructor_rejects_empty_id()
    {
        var action = () => new SceneDeviceAction(Guid.Empty, Guid.NewGuid(), Guid.NewGuid(), "state", "{}", DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("id");
    }

    [Fact]
    public void SceneDeviceAction_constructor_rejects_empty_sceneId()
    {
        var action = () => new SceneDeviceAction(Guid.NewGuid(), Guid.Empty, Guid.NewGuid(), "state", "{}", DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("sceneId");
    }

    [Fact]
    public void SceneDeviceAction_constructor_rejects_empty_deviceId()
    {
        var action = () => new SceneDeviceAction(Guid.NewGuid(), Guid.NewGuid(), Guid.Empty, "state", "{}", DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("logicalDeviceId");
    }

    [Fact]
    public void SceneDeviceAction_constructor_rejects_blank_capabilityKey()
    {
        var action = () => new SceneDeviceAction(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "  ", "{}", DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentException>().WithParameterName("capabilityKey");
    }

    [Fact]
    public void SceneDeviceAction_constructor_rejects_null_targetValueJson()
    {
        var action = () => new SceneDeviceAction(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "state", null!, DateTimeOffset.UtcNow);

        action.Should().Throw<ArgumentNullException>().WithParameterName("targetValueJson");
    }

    [Fact]
    public void SceneDeviceAction_constructor_sets_properties()
    {
        var id = Guid.NewGuid();
        var sceneId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var action = new SceneDeviceAction(id, sceneId, deviceId, " state ", "{\"value\":\"on\"}", now);

        action.Id.Should().Be(id);
        action.SceneId.Should().Be(sceneId);
        action.LogicalDeviceId.Should().Be(deviceId);
        action.CapabilityKey.Should().Be("state");
        action.TargetValueJson.Should().Be("{\"value\":\"on\"}");
        action.CreatedAtUtc.Should().Be(now);
    }

    [Fact]
    public void SceneDeviceAction_Update_changes_fields()
    {
        var action = new SceneDeviceAction(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "state", "{}", DateTimeOffset.UtcNow);

        action.Update(" brightness ", "{\"value\":50}");

        action.CapabilityKey.Should().Be("brightness");
        action.TargetValueJson.Should().Be("{\"value\":50}");
    }

    [Fact]
    public void SceneDeviceAction_Update_rejects_blank_capabilityKey()
    {
        var action = new SceneDeviceAction(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "state", "{}", DateTimeOffset.UtcNow);

        var act = () => action.Update("  ", "{}");

        act.Should().Throw<ArgumentException>().WithParameterName("capabilityKey");
    }

    [Fact]
    public void SceneDeviceAction_Update_rejects_null_targetValueJson()
    {
        var action = new SceneDeviceAction(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "state", "{}", DateTimeOffset.UtcNow);

        var act = () => action.Update("state", null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("targetValueJson");
    }
}
