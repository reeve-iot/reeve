using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Requests;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class LogicalDevicesApiTests(ReeveApiFactory factory) : IDisposable
{
    private readonly HttpClient client = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
    }

    [Fact]
    public async Task GetById_returns_dto()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var logicalDeviceId = await factory.CreateLogicalDeviceAsync("Light", "Kitchen Light", null, pluginId, "ext-1");

        var response = await client.GetAsync($"api/logical-devices/{logicalDeviceId}");

        response.EnsureSuccessStatusCode();
        var dto = await response.Content.ReadFromJsonAsync<LogicalDeviceDto>();
        dto.Should().NotBeNull();
        dto!.Id.Should().Be(logicalDeviceId);
        dto.FriendlyName.Should().Be("Kitchen Light");
    }

    [Fact]
    public async Task List_paginates_and_filters_by_room_and_search()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var roomId = await factory.CreateRoomAsync("Kitchen");
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        await factory.CreateLogicalDeviceAsync("Light", "Kitchen Light", roomId, pluginId, "ext-1");
        await factory.CreateLogicalDeviceAsync("Switch", "Kitchen Switch", roomId, pluginId, "ext-2");
        await factory.CreateLogicalDeviceAsync("Light", "Living Room Light", null, pluginId, "ext-3");

        var response = await client.GetAsync($"api/logical-devices?roomId={roomId}&searchTerm=Light&pageIndex=0&pageSize=10");

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<PagedResult<LogicalDeviceDto>>();
        result.Should().NotBeNull();
        result!.Items.Should().HaveCount(1);
        result.Items[0].FriendlyName.Should().Be("Kitchen Light");

        var secondPageResponse = await client.GetAsync($"api/logical-devices?roomId={roomId}&pageIndex=1&pageSize=1");

        secondPageResponse.EnsureSuccessStatusCode();
        var secondPageResult = await secondPageResponse.Content.ReadFromJsonAsync<PagedResult<LogicalDeviceDto>>();
        secondPageResult.Should().NotBeNull();
        secondPageResult!.Items.Should().HaveCount(1);
        secondPageResult.Items[0].FriendlyName.Should().Be("Kitchen Switch");
    }

    [Fact]
    public async Task List_negative_page_index_returns_400()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("api/logical-devices?pageIndex=-1");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Merge_returns_target_id()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var targetId = await factory.CreateLogicalDeviceAsync("Light", "Target", null, pluginId, "ext-1");
        var sourceId = await factory.CreateLogicalDeviceAsync("Light", "Source", null, pluginId, "ext-2");

        var response = await client.PostAsync($"api/logical-devices/{targetId}/merge/{sourceId}", null);

        response.EnsureSuccessStatusCode();
        var mergedId = await response.Content.ReadFromJsonAsync<Guid>();
        mergedId.Should().Be(targetId);
    }

    [Fact]
    public async Task DetachSource_returns_new_logical_device_dto()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var targetId = await factory.CreateLogicalDeviceAsync("Light", "Target", null, pluginId, "ext-1");
        var sourceLogicalId = await factory.CreateLogicalDeviceAsync("Light", "Source", null, pluginId, "ext-2");

        await client.PostAsync($"api/logical-devices/{targetId}/merge/{sourceLogicalId}", null);

        var targetDto = await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{targetId}");
        var sourceId = targetDto!.Sources.First(s => s.ExternalId == "ext-2").Id;

        var response = await client.PostAsync($"api/logical-devices/{targetId}/sources/{sourceId}/detach", null);

        response.EnsureSuccessStatusCode();
        var detached = await response.Content.ReadFromJsonAsync<DetachedLogicalDeviceDto>();
        detached.Should().NotBeNull();
        detached!.NewLogicalDeviceId.Should().NotBeEmpty();
        detached.NewLogicalDeviceId.Should().NotBe(targetId);
    }

    [Fact]
    public async Task PromotePrimary_returns_204()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var targetId = await factory.CreateLogicalDeviceAsync("Light", "Target", null, pluginId, "ext-1");
        var sourceLogicalId = await factory.CreateLogicalDeviceAsync("Light", "Source", null, pluginId, "ext-2");
        await client.PostAsync($"api/logical-devices/{targetId}/merge/{sourceLogicalId}", null);

        var targetDto = await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{targetId}");
        var sourceId = targetDto!.Sources.First(s => s.ExternalId == "ext-2").Id;

        var response = await client.PostAsync($"api/logical-devices/{targetId}/sources/{sourceId}/promote", null);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task SetFailoverPolicy_returns_204_and_persists()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "Light", null, pluginId, "ext-1");

        var response = await client.PutAsJsonAsync($"api/logical-devices/{id}/failover-policy", new SetFailoverPolicyRequest(FailoverPolicy.Sticky));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var updated = await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{id}");
        updated!.FailoverPolicy.Should().Be(FailoverPolicy.Sticky);
    }

    [Fact]
    public async Task SetBasicTilePreferences_stores_declared_preferences()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin", isEnabled: false);
        var id = await factory.CreateLogicalDeviceAsync("Light", "Light", null, pluginId, "ext-1",
            new CapabilityAvailabilityDescriptor(DeviceType.Light,
                [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, Controllable: true, "Channels")
                {
                    Channels = [new ChannelDeclaration(2, "gang-2", "Gang 2")],
                }]));

        var response = await client.PutAsJsonAsync($"api/logical-devices/{id}/basic-tile",
            new BasicTilePreferencesDto("outlet.channels[2].isOn", BasicTileStateLineDto.FromKeys(["outlet.channels"]), BasicTileVisibility.Shown));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var updated = await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{id}");
        updated!.BasicTilePreferences.Should().BeEquivalentTo(new BasicTilePreferencesDto("outlet.channels[2].isOn", BasicTileStateLineDto.FromKeys(["outlet.channels"]), BasicTileVisibility.Shown));
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDbContext>();
        var audit = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
            db.AuditEntries.Where(entry => entry.EventType == "devices.basic_tile_preferences.updated"));
        audit.MetadataJson.Should().NotContain("IsAuto");
        await factory.Notifier.Received(1).NotifyLogicalDeviceChangedAsync(Arg.Is<LogicalDeviceChangedEvent>(item => item.LogicalDeviceId == id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetBasicTilePreferences_lets_only_a_switch_or_an_outlet_be_shown_as_a_light()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var switchId = await factory.CreateLogicalDeviceAsync("Switch", "Wall switch", null, pluginId, "ext-switch",
            new CapabilityAvailabilityDescriptor(DeviceType.Switch, []));
        var fanId = await factory.CreateLogicalDeviceAsync("Fan", "Fan", null, pluginId, "ext-fan",
            new CapabilityAvailabilityDescriptor(DeviceType.Fan, []));
        var asLight = new BasicTilePreferencesDto("auto", BasicTileStateLineDto.Auto, BasicTileVisibility.Auto)
        {
            PresentsAs = BasicTilePresentation.Light,
        };

        var accepted = await client.PutAsJsonAsync($"api/logical-devices/{switchId}/basic-tile", asLight);
        var refused = await client.PutAsJsonAsync($"api/logical-devices/{fanId}/basic-tile", asLight);

        accepted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var updated = await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{switchId}");
        updated!.BasicTilePreferences!.PresentsAs.Should().Be(BasicTilePresentation.Light);
    }

    [Fact]
    public async Task SetBasicTilePreferences_lets_only_a_switch_be_shown_as_an_outlet()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var switchId = await factory.CreateLogicalDeviceAsync("Switch", "Wall switch", null, pluginId, "ext-switch",
            new CapabilityAvailabilityDescriptor(DeviceType.Switch, []));
        var outletId = await factory.CreateLogicalDeviceAsync("Outlet", "Socket", null, pluginId, "ext-outlet",
            new CapabilityAvailabilityDescriptor(DeviceType.Outlet, []));
        var asOutlet = new BasicTilePreferencesDto("auto", BasicTileStateLineDto.Auto, BasicTileVisibility.Auto)
        {
            PresentsAs = BasicTilePresentation.Outlet,
        };

        var accepted = await client.PutAsJsonAsync($"api/logical-devices/{switchId}/basic-tile", asOutlet);
        var refused = await client.PutAsJsonAsync($"api/logical-devices/{outletId}/basic-tile", asOutlet);

        accepted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var updated = await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{switchId}");
        updated!.BasicTilePreferences!.PresentsAs.Should().Be(BasicTilePresentation.Outlet);
    }

    [Fact]
    public async Task SetBasicTilePreferences_rejects_undeclared_capability()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "Light", null, pluginId, "ext-1",
            new CapabilityAvailabilityDescriptor(DeviceType.Light,
                [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, Controllable: true, "Channels")
                {
                    Channels = [new ChannelDeclaration(2, "gang-2", "Gang 2")],
                }]));

        var response = await client.PutAsJsonAsync($"api/logical-devices/{id}/basic-tile",
            new BasicTilePreferencesDto("outlet.channels[3].isOn", BasicTileStateLineDto.Auto, BasicTileVisibility.Auto));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var flatKeyResponse = await client.PutAsJsonAsync($"api/logical-devices/{id}/basic-tile",
            new BasicTilePreferencesDto("brightness", BasicTileStateLineDto.Auto, BasicTileVisibility.Auto));

        flatKeyResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var scenePlugin = await factory.CreatePluginInstanceAsync("scene-test", "Scene Test");
        var sceneId = await factory.CreateLogicalDeviceAsync("SceneController", "Remote", null, scenePlugin, "scene-1",
            new CapabilityAvailabilityDescriptor(DeviceType.SceneController,
                [new CapabilityAvailability("scenecontroller.channels", CapabilityKind.Channel, Controllable: true, "Buttons")
                {
                    Channels = [new ChannelDeclaration(0, "button-0", "Button 0")],
                }]));
        var sceneGangResponse = await client.PutAsJsonAsync($"api/logical-devices/{sceneId}/basic-tile",
            new BasicTilePreferencesDto("scenecontroller.channels[0].isOn", BasicTileStateLineDto.Auto, BasicTileVisibility.Auto));
        sceneGangResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task SetBasicTilePreferences_offline_device_allows_reset_and_rejects_keys()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "Light", null, pluginId, "ext-1");
        await factory.SetSourceHealthAsync(id, Reeve.Domain.Entities.SourceHealth.Offline);
        await factory.GrantDevicesManageAsync();
        var uri = $"api/logical-devices/{id}/basic-tile";

        var reset = await client.PutAsJsonAsync(uri,
            new BasicTilePreferencesDto("auto", BasicTileStateLineDto.Auto, BasicTileVisibility.Auto));
        reset.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{id}"))!.BasicTilePreferences.Should().BeNull();

        var rejected = await client.PutAsJsonAsync(uri,
            new BasicTilePreferencesDto("brightness", BasicTileStateLineDto.Auto, BasicTileVisibility.Auto));
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task SetBasicTilePreferences_returns_not_found_for_unknown_device()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();

        var response = await client.PutAsJsonAsync($"api/logical-devices/{Guid.NewGuid()}/basic-tile",
            new BasicTilePreferencesDto("auto", BasicTileStateLineDto.Auto, BasicTileVisibility.Auto));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public void Basic_tile_preferences_wire_json_matches_spa_contract()
    {
        var options = factory.Services.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        var payload = JsonSerializer.Serialize(new BasicTilePreferencesDto(
            "outlet.channels[2].isOn", BasicTileStateLineDto.FromKeys(["outlet.channels", "temperature"]), BasicTileVisibility.Hidden), options);
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        root.GetProperty("quickAction").GetString().Should().Be("outlet.channels[2].isOn");
        root.GetProperty("stateLine")[0].GetString().Should().Be("outlet.channels");
        root.GetProperty("visibility").GetString().Should().Be("hidden");
    }

    [Fact]
    public async Task SetBasicTilePreferences_requires_devices_manage()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "Light", null, pluginId, "ext-1");

        var response = await client.PutAsJsonAsync($"api/logical-devices/{id}/basic-tile",
            new BasicTilePreferencesDto("auto", BasicTileStateLineDto.Auto, BasicTileVisibility.Auto));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task SetBasicTilePreferences_auto_resets_to_absent()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "Light", null, pluginId, "ext-1");
        var uri = $"api/logical-devices/{id}/basic-tile";
        await client.PutAsJsonAsync(uri, new BasicTilePreferencesDto("none", BasicTileStateLineDto.Auto, BasicTileVisibility.Hidden));

        var response = await client.PutAsJsonAsync(uri, new BasicTilePreferencesDto("auto", BasicTileStateLineDto.Auto, BasicTileVisibility.Auto));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{id}"))!.BasicTilePreferences.Should().BeNull();
    }

    [Fact]
    public async Task SetAverageTemperatureExclusion_persists_and_reaches_the_typed_list_and_detail()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreateStoppedPluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("WaterHeater", "Boiler", null, pluginId, "ext-1");
        var uri = $"api/logical-devices/{id}/average-temperature-exclusion";

        var response = await client.PutAsJsonAsync(uri, new SetAverageTemperatureExclusionRequest(true));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{id}"))!.ExcludeFromAverageTemperature.Should().BeTrue();
        (await client.GetFromJsonAsync<IReadOnlyCollection<TypedDeviceSummaryResponse>>("api/devices"))!
            .Single(device => device.Id == id).ExcludeFromAverageTemperature.Should().BeTrue();
        (await client.GetFromJsonAsync<TypedDeviceDetailResponse>($"api/devices/{id}"))!.ExcludeFromAverageTemperature.Should().BeTrue();
        await factory.Notifier.Received(1).NotifyLogicalDeviceChangedAsync(
            Arg.Is<LogicalDeviceChangedEvent>(item => item.LogicalDeviceId == id && item.Snapshot.ExcludeFromAverageTemperature),
            Arg.Any<CancellationToken>());

        (await client.PutAsJsonAsync(uri, new SetAverageTemperatureExclusionRequest(false))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{id}"))!.ExcludeFromAverageTemperature.Should().BeFalse();
    }

    [Fact]
    public async Task SetAverageTemperatureExclusion_refuses_to_exclude_a_device_without_a_temperature_but_always_includes()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "Lamp", null, pluginId, "ext-1");
        var uri = $"api/logical-devices/{id}/average-temperature-exclusion";

        var exclude = await client.PutAsJsonAsync(uri, new SetAverageTemperatureExclusionRequest(true));
        var include = await client.PutAsJsonAsync(uri, new SetAverageTemperatureExclusionRequest(false));

        exclude.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await exclude.Content.ReadFromJsonAsync<ProblemDetails>())!.Status.Should().Be(400, "the refusal is a problem document");
        include.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{id}"))!.ExcludeFromAverageTemperature.Should().BeFalse();
    }

    [Fact]
    public async Task SetAverageTemperatureExclusion_requires_devices_manage()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Sensor", "Outdoor", null, pluginId, "ext-1");

        var response = await client.PutAsJsonAsync($"api/logical-devices/{id}/average-temperature-exclusion",
            new SetAverageTemperatureExclusionRequest(true));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task SetAverageTemperatureExclusion_refuses_a_body_without_a_value_and_an_unknown_device()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Sensor", "Outdoor", null, pluginId, "ext-1");

        var empty = await client.PutAsync($"api/logical-devices/{id}/average-temperature-exclusion",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        var unknown = await client.PutAsJsonAsync($"api/logical-devices/{Guid.NewGuid()}/average-temperature-exclusion",
            new SetAverageTemperatureExclusionRequest(true));

        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{id}"))!.ExcludeFromAverageTemperature.Should().BeFalse();
    }

    [Fact]
    public async Task Rename_returns_204_and_persists()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "Light", null, pluginId, "ext-1");

        var response = await client.PutAsJsonAsync($"api/logical-devices/{id}/name", new RenameLogicalDeviceRequest("New Name"));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var updated = await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{id}");
        updated!.FriendlyName.Should().Be("New Name");
    }

    [Fact]
    public async Task AssignRoom_returns_204_and_persists()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var roomId = await factory.CreateRoomAsync("Kitchen");
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "Light", null, pluginId, "ext-1");

        var response = await client.PutAsJsonAsync($"api/logical-devices/{id}/room", new AssignRoomRequest(roomId));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var updated = await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{id}");
        updated!.RoomId.Should().Be(roomId);
    }

    [Fact]
    public async Task AssignRoom_unknown_room_returns_400()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "Light", null, pluginId, "ext-1");

        var response = await client.PutAsJsonAsync($"api/logical-devices/{id}/room", new AssignRoomRequest(Guid.NewGuid()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ReorderPriorities_returns_204_and_persists()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var targetId = await factory.CreateLogicalDeviceAsync("Light", "Target", null, pluginId, "ext-1");
        var sourceLogicalId = await factory.CreateLogicalDeviceAsync("Light", "Source", null, pluginId, "ext-2");
        await client.PostAsync($"api/logical-devices/{targetId}/merge/{sourceLogicalId}", null);

        var targetDto = await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{targetId}");
        var ids = targetDto!.Sources.Select(s => s.Id).Reverse().ToList();

        var response = await client.PutAsJsonAsync($"api/logical-devices/{targetId}/source-priorities", new ReorderPrioritiesRequest(ids));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var updated = await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{targetId}");
        updated!.Sources.Select(s => s.Id).Should().Equal(ids);
    }

    [Fact]
    public async Task GetActiveSource_returns_active_source_id()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin", isEnabled: false);
        var id = await factory.CreateLogicalDeviceAsync("Light", "Light", null, pluginId, "ext-1");
        var dto = await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{id}");
        var sourceId = dto!.Sources[0].Id;

        var response = await client.GetAsync($"api/logical-devices/{id}/active-source");

        response.EnsureSuccessStatusCode();
        var activeId = await response.Content.ReadFromJsonAsync<Guid?>();
        activeId.Should().Be(sourceId);
    }

    [Fact]
    public async Task Remove_returns_204_and_deletes_device()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "Doomed", null, pluginId, "ext-1");

        var response = await client.DeleteAsync($"api/logical-devices/{id}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var getResponse = await client.GetAsync($"api/logical-devices/{id}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Remove_unknown_id_returns_404()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();

        var response = await client.DeleteAsync($"api/logical-devices/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Remove_device_backing_a_utility_meter_returns_409_and_deletes_nothing()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Sensor", "Meter source", null, pluginId, "ext-1");
        var meterId = await factory.CreateUtilityMeterAsync(id);

        var response = await client.DeleteAsync($"api/logical-devices/{id}");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var getResponse = await client.GetAsync($"api/logical-devices/{id}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var metersResponse = await client.GetAsync("api/utility/meters");
        metersResponse.EnsureSuccessStatusCode();
        (await metersResponse.Content.ReadAsStringAsync()).Should().Contain(meterId.ToString());
    }

    [Fact]
    public async Task Remove_second_delete_returns_404()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "Doomed twice", null, pluginId, "ext-1");

        var first = await client.DeleteAsync($"api/logical-devices/{id}");
        first.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var second = await client.DeleteAsync($"api/logical-devices/{id}");

        second.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetMergeSuggestions_returns_non_dismissed()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id1 = await factory.CreateLogicalDeviceAsync("Light", "L1", null, pluginId, "ext-1");
        var id2 = await factory.CreateLogicalDeviceAsync("Light", "L2", null, pluginId, "ext-2");
        var id3 = await factory.CreateLogicalDeviceAsync("Light", "L3", null, pluginId, "ext-3");

        await factory.CreateMergeSuggestionAsync(id1, id2, (Reeve.Domain.Entities.MergeMatchKind)MergeMatchKind.Ieee, "val1");
        var dismissedId = await factory.CreateMergeSuggestionAsync(id1, id3, (Reeve.Domain.Entities.MergeMatchKind)MergeMatchKind.Ieee, "val2");

        await client.DeleteAsync($"api/merge-suggestions/{dismissedId}");

        var response = await client.GetAsync("api/merge-suggestions");

        response.EnsureSuccessStatusCode();
        var suggestions = await response.Content.ReadFromJsonAsync<IReadOnlyList<MergeSuggestionDto>>();
        suggestions.Should().NotBeNull();
        suggestions.Should().ContainSingle();
        suggestions![0].MatchValue.Should().Be("val1");
    }

    [Fact]
    public async Task GetById_unknown_returns_404()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync($"api/logical-devices/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Merge_self_returns_409()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "L1", null, pluginId, "ext-1");

        var response = await client.PostAsync($"api/logical-devices/{id}/merge/{id}", null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Merge_mismatched_type_returns_409()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var targetId = await factory.CreateLogicalDeviceAsync("Light", "L1", null, pluginId, "ext-1");
        var sourceId = await factory.CreateLogicalDeviceAsync("Switch", "L2", null, pluginId, "ext-2");

        var response = await client.PostAsync($"api/logical-devices/{targetId}/merge/{sourceId}", null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task DetachSource_only_source_returns_409()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "L1", null, pluginId, "ext-1");
        var dto = await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{id}");
        var sourceId = dto!.Sources[0].Id;

        var response = await client.PostAsync($"api/logical-devices/{id}/sources/{sourceId}/detach", null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task PromotePrimary_unknown_source_returns_404()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "L1", null, pluginId, "ext-1");

        var response = await client.PostAsync($"api/logical-devices/{id}/sources/{Guid.NewGuid()}/promote", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Rename_empty_returns_400()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "L1", null, pluginId, "ext-1");

        var response = await client.PutAsJsonAsync($"api/logical-devices/{id}/name", new RenameLogicalDeviceRequest(" "));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ReorderPriorities_unknown_id_returns_409()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var id = await factory.CreateLogicalDeviceAsync("Light", "L1", null, pluginId, "ext-1");

        var response = await client.PutAsJsonAsync($"api/logical-devices/{id}/source-priorities", new ReorderPrioritiesRequest([Guid.NewGuid()]));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task DismissMergeSuggestion_unknown_returns_404()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var response = await client.DeleteAsync($"api/merge-suggestions/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Merge_then_GetById_shows_merged_sources()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var targetId = await factory.CreateLogicalDeviceAsync("Light", "Target", null, pluginId, "ext-1");
        var sourceLogicalId = await factory.CreateLogicalDeviceAsync("Light", "Source", null, pluginId, "ext-2");

        await client.PostAsync($"api/logical-devices/{targetId}/merge/{sourceLogicalId}", null);
        var response = await client.GetAsync($"api/logical-devices/{targetId}");

        response.EnsureSuccessStatusCode();
        var dto = await response.Content.ReadFromJsonAsync<LogicalDeviceDto>();
        dto!.Sources.Should().HaveCount(2);
        dto.Sources.Should().Contain(s => s.ExternalId == "ext-1");
        dto.Sources.Should().Contain(s => s.ExternalId == "ext-2");
    }

    [Fact]
    public async Task Detach_then_GetById_shows_remaining_source_only()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("test", "Test Plugin");
        var targetId = await factory.CreateLogicalDeviceAsync("Light", "Target", null, pluginId, "ext-1");
        var sourceLogicalId = await factory.CreateLogicalDeviceAsync("Light", "Source", null, pluginId, "ext-2");
        await client.PostAsync($"api/logical-devices/{targetId}/merge/{sourceLogicalId}", null);

        var targetDtoBefore = await client.GetFromJsonAsync<LogicalDeviceDto>($"api/logical-devices/{targetId}");
        var sourceId = targetDtoBefore!.Sources.First(s => s.ExternalId == "ext-2").Id;

        await client.PostAsync($"api/logical-devices/{targetId}/sources/{sourceId}/detach", null);
        var response = await client.GetAsync($"api/logical-devices/{targetId}");

        response.EnsureSuccessStatusCode();
        var dto = await response.Content.ReadFromJsonAsync<LogicalDeviceDto>();
        dto!.Sources.Should().HaveCount(1);
        dto.Sources[0].ExternalId.Should().Be("ext-1");
    }

    [Fact]
    public async Task Unauthenticated_request_returns_401()
    {
        TestAuthHandler.UserId = Guid.Empty;

        var response = await client.GetAsync("api/logical-devices");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
