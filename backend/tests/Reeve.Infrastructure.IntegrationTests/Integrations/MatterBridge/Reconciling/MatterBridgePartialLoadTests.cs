using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.Changes;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;

namespace Reeve.Infrastructure.IntegrationTests.Integrations.MatterBridge.Reconciling;

[Collection("InfrastructureIntegration")]
public sealed class MatterBridgePartialLoadTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 10, 24, 9, 0, 0, TimeSpan.Zero);

    private readonly PartedGroupRig<MatterBridgeRows> rig = new(ConfigGroup.Matter, MatterBridgeStateLoader.Parts);
    private readonly Guid userId = Guid.NewGuid();
    private readonly Guid pluginId = Guid.NewGuid();
    private readonly Guid sceneId = Guid.NewGuid();
    private LogicalDevice exposed = null!;
    private LogicalDevice unexposed = null!;

    public async ValueTask InitializeAsync()
    {
        var db = rig.Db;
        db.SeedUser(userId);
        db.SeedPluginInstance(pluginId);
        exposed = AddDevice("exposed");
        unexposed = AddDevice("unexposed");
        db.DeviceCloudExposures.Add(Exposure(exposed.Id));
        db.Scenes.Add(new Scene(sceneId, "Evening", null, null, null, true, userId, Now));
        db.SceneBridgeExposures.Add(new SceneBridgeExposure(sceneId, true));
        await db.SaveChangesAsync();
    }

    public ValueTask DisposeAsync() => rig.DisposeAsync();

    [Fact]
    public Task The_options_are_read_again() => rig.AssertPartialEqualsFullAsync(() =>
    {
        rig.Db.IntegrationSettings.Add(new IntegrationSetting(
            Guid.NewGuid(), MatterBridgeWellKnownIds.SettingsKey, "config", """{"enabled":true,"instanceId":"stored"}""", Now));
        return rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_new_exposure_is_read() => rig.AssertPartialEqualsFullAsync(() =>
    {
        rig.Db.DeviceCloudExposures.Add(Exposure(unexposed.Id));
        return rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_renamed_scene_is_read() => rig.AssertPartialEqualsFullAsync(async () =>
    {
        var scene = await rig.Db.Scenes.SingleAsync(row => row.Id == sceneId);
        rig.Db.Entry(scene).Property(row => row.Name).CurrentValue = "Night";
        await rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_new_area_label_is_read() => rig.AssertPartialEqualsFullAsync(() =>
    {
        rig.Db.DeviceAreaLabels.Add(new DeviceAreaLabel(exposed.Id, "7", "Cooking room"));
        return rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_new_descriptor_is_read() => rig.AssertPartialEqualsFullAsync(() =>
    {
        rig.Db.Add(new DeviceCurrentState(
            exposed.Sources.Single().Id, null, Now, Now, capabilityDescriptorJson: JsonDocument.Parse("""{"n":1}""")));
        return rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_deleted_device_takes_what_hung_on_it() => rig.AssertPartialEqualsFullAsync(
        () => rig.Db.LogicalDevices.Where(device => device.Id == exposed.Id).ExecuteDeleteAsync());

    [Fact]
    public Task Two_parts_saved_together_are_both_read() => rig.AssertPartialEqualsFullAsync(() =>
    {
        rig.Db.DeviceAreaLabels.Add(new DeviceAreaLabel(exposed.Id, "7", "Cooking room"));
        rig.Db.DeviceCloudExposures.Add(Exposure(unexposed.Id));
        return rig.Db.SaveChangesAsync();
    });

    private DeviceCloudExposure Exposure(Guid deviceId) =>
        new(deviceId, pluginId, JsonDocument.Parse("""{"isExposed":true}"""), Now);

    private LogicalDevice AddDevice(string externalId)
    {
        var device = new LogicalDevice(
            Guid.NewGuid(), "Light", "Lamp", null, new DeviceSource(pluginId, externalId, "Light", null, Now), Now);
        rig.Db.LogicalDevices.Add(device);
        return device;
    }
}
