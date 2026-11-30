using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Integrations;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ClusterCapture;

[Collection("InfrastructureIntegration")]
public sealed class ExplicitAppendExposureTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    private static readonly DateTimeOffset Moment = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Saving_the_bridge_options_appends_matter_bridge()
    {
        var entries = await world.CapturedByServicesAsync(sp => sp.GetRequiredService<IMatterBridgeIntegrationService>().UpdateConfigAsync(
            Guid.NewGuid(),
            new UpdateMatterBridgeConfigRequest(false, null, null, null, null, null, false, null)));

        entries.Should().Equal([("matter_bridge", (string?)null)]);
    }

    [Fact]
    public async Task A_failed_append_leaves_the_bridge_options_unsaved()
    {
        await using (var seed = world.Scope())
        {
            await seed.ServiceProvider.GetRequiredService<IMatterBridgeIntegrationService>().UpdateConfigAsync(
                Guid.NewGuid(), new UpdateMatterBridgeConfigRequest(false, null, null, null, null, "kept-label", false, null));
        }

        var failed = await world.AppendFailsAsync(sp => sp.GetRequiredService<IMatterBridgeIntegrationService>().UpdateConfigAsync(
            Guid.NewGuid(), new UpdateMatterBridgeConfigRequest(false, null, null, null, null, "lost-label", false, null)));

        failed.Should().BeTrue();
        var stored = (string)(await world.ScalarAsync($"""SELECT "ValueJson"::text FROM integration.integration_settings WHERE "IntegrationKey" = '{MatterBridgeWellKnownIds.SettingsKey}' AND "SettingKey" = 'config'"""))!;
        stored.Should().Contain("kept-label").And.NotContain("lost-label");
    }

    [Fact]
    public async Task Setting_one_exposure_key_appends_matter_bridge_for_the_device()
    {
        var device = await SeedDeviceAsync();

        var entries = await world.CapturedByServicesAsync(sp => sp.GetRequiredService<IDeviceExposureMetadataStore>()
            .SetKeyAsync(device, world.PluginInstanceId, DeviceExposureMetadataKeys.ExposedKey, "true", Moment, CancellationToken.None));

        entries.Should().Equal([("matter_bridge", device.ToString())]);
    }

    [Fact]
    public async Task A_failed_append_leaves_the_exposure_key_unset()
    {
        var device = await SeedDeviceAsync();

        var failed = await world.AppendFailsAsync(sp => sp.GetRequiredService<IDeviceExposureMetadataStore>()
            .SetKeyAsync(device, world.PluginInstanceId, DeviceExposureMetadataKeys.ExposedKey, "true", Moment, CancellationToken.None));

        failed.Should().BeTrue();
        (await ExposureRowsAsync(device)).Should().Be(0L);
    }

    [Fact]
    public async Task Replacing_the_plugin_keys_appends_matter_bridge_for_the_device()
    {
        var device = await SeedDeviceAsync();

        var entries = await world.CapturedByServicesAsync(sp => sp.GetRequiredService<IDeviceExposureMetadataStore>()
            .ReplacePluginKeysAsync(device, world.PluginInstanceId, """{"cloud":1}""", Moment, CancellationToken.None));

        entries.Should().Equal([("matter_bridge", device.ToString())]);
    }

    [Fact]
    public async Task A_failed_append_leaves_the_plugin_keys_unreplaced()
    {
        var device = await SeedDeviceAsync();

        var failed = await world.AppendFailsAsync(sp => sp.GetRequiredService<IDeviceExposureMetadataStore>()
            .ReplacePluginKeysAsync(device, world.PluginInstanceId, """{"cloud":1}""", Moment, CancellationToken.None));

        failed.Should().BeTrue();
        (await ExposureRowsAsync(device)).Should().Be(0L);
    }

    [Fact]
    public async Task Clearing_the_plugin_keys_appends_matter_bridge_only_when_it_removed_something()
    {
        var device = await SeedDeviceAsync();
        await using (var seed = world.Scope())
        {
            await seed.ServiceProvider.GetRequiredService<IDeviceExposureMetadataStore>()
                .ReplacePluginKeysAsync(device, world.PluginInstanceId, """{"cloud":1}""", Moment, CancellationToken.None);
        }

        var removed = await world.CapturedByServicesAsync(sp => sp.GetRequiredService<IDeviceExposureMetadataStore>()
            .ClearPluginKeysAsync(device, Moment, CancellationToken.None));
        var nothingLeft = await world.CapturedByServicesAsync(sp => sp.GetRequiredService<IDeviceExposureMetadataStore>()
            .ClearPluginKeysAsync(device, Moment, CancellationToken.None));

        removed.Should().Equal([("matter_bridge", device.ToString())]);
        nothingLeft.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_append_leaves_the_plugin_keys_in_place()
    {
        var device = await SeedDeviceAsync();
        await using (var seed = world.Scope())
        {
            await seed.ServiceProvider.GetRequiredService<IDeviceExposureMetadataStore>()
                .ReplacePluginKeysAsync(device, world.PluginInstanceId, """{"cloud":1}""", Moment, CancellationToken.None);
        }

        var failed = await world.AppendFailsAsync(sp => sp.GetRequiredService<IDeviceExposureMetadataStore>()
            .ClearPluginKeysAsync(device, Moment, CancellationToken.None));

        failed.Should().BeTrue();
        (await ExposureRowsAsync(device)).Should().Be(1L);
    }

    [Fact]
    public async Task Setting_a_scene_exposure_appends_matter_bridge()
    {
        var entries = await world.CapturedByServicesAsync(sp => sp.GetRequiredService<IMatterBridgeIntegrationService>()
            .SetSceneExposureAsync(Guid.NewGuid(), world.SceneId, new UpdateMatterBridgeSceneExposureRequest(true)));

        entries.Should().Equal([("matter_bridge", (string?)null)]);
    }

    [Fact]
    public async Task A_failed_append_leaves_the_scene_exposure_unset()
    {
        var scene = Guid.NewGuid();
        await using (var seed = world.Scope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.Scenes.Add(new Scene(scene, "Atomic", null, null, null, true, world.UserId, Moment));
            await db.SaveChangesAsync();
        }

        var failed = await world.AppendFailsAsync(sp => sp.GetRequiredService<IMatterBridgeIntegrationService>()
            .SetSceneExposureAsync(Guid.NewGuid(), scene, new UpdateMatterBridgeSceneExposureRequest(true)));

        failed.Should().BeTrue();
        (await world.ScalarAsync($"SELECT count(*) FROM integration.scene_bridge_exposure WHERE scene_id = '{scene}'")).Should().Be(0L);
    }

    private async Task<Guid> SeedDeviceAsync()
    {
        var id = Guid.NewGuid();
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var source = new DeviceSource(world.PluginInstanceId, $"exposure-{id:N}", "Light", null, Moment);
        db.LogicalDevices.Add(new LogicalDevice(id, "Light", "Exposure lamp", null, source, Moment));
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<long> ExposureRowsAsync(Guid device) =>
        (long)(await world.ScalarAsync($"SELECT count(*) FROM integration.device_cloud_exposure WHERE logical_device_id = '{device}'"))!;

}
