using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PhysicalDevicesApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly List<Guid> registeredPluginInstances = [];

    public PhysicalDevicesApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
    }

    public void Dispose()
    {
        foreach (var instanceId in registeredPluginInstances)
        {
            factory.UnregisterOnboardingProviderForTests(instanceId);
        }

        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.ExcludedPermissions.Clear();
        factory.Clock.Reset();
    }

    [Fact]
    public async Task Command_to_a_source_reaches_that_sources_plugin_instance_and_external_id()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var (activePlugin, activeInstanceId) = await RegisterRecordingPluginAsync("fake-typed-active");
        var (standbyPlugin, standbyInstanceId) = await RegisterRecordingPluginAsync("fake-typed-standby");

        var (_, _, standbySourceId) = await SeedTwoSourceLightAsync(
            activeInstanceId, standbyInstanceId,
            activeDescriptor: LightDescriptor(brightness: true),
            standbyDescriptor: LightDescriptor(brightness: true));

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Light, [DeviceCommandValue.Toggle("light.isOn", true)]);

        var response = await client.PostAsJsonAsync(
            $"api/devices/sources/{standbySourceId}/canonical-commands", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        standbyPlugin.TypedCalls.Should().ContainSingle();
        standbyPlugin.TypedCalls[0].ExternalId.Should().Be("ext-standby");
        standbyPlugin.TypedCalls[0].Command.Values.Should().ContainSingle(v => v.Key == "light.isOn");
        activePlugin.TypedCalls.Should().BeEmpty("a source-targeted command must not fail over to the active source");
    }

    [Fact]
    public async Task Command_is_rejected_when_the_capability_is_absent_from_THAT_sources_descriptor()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var (activePlugin, activeInstanceId) = await RegisterRecordingPluginAsync("fake-typed-active");
        var (standbyPlugin, standbyInstanceId) = await RegisterRecordingPluginAsync("fake-typed-standby");

        var (_, activeSourceId, standbySourceId) = await SeedTwoSourceLightAsync(
            activeInstanceId, standbyInstanceId,
            activeDescriptor: LightDescriptor(brightness: true),
            standbyDescriptor: LightDescriptor(brightness: false));

        var brightness = new CanonicalDeviceCommandRequest(
            DeviceType.Light, [DeviceCommandValue.Number("light.brightness", 42)]);

        var rejected = await client.PostAsJsonAsync(
            $"api/devices/sources/{standbySourceId}/canonical-commands", brightness);

        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "the commanded source's own descriptor does not declare light.brightness");
        standbyPlugin.TypedCalls.Should().BeEmpty("validation must reject before any plugin dispatch");
        activePlugin.TypedCalls.Should().BeEmpty();

        var accepted = await client.PostAsJsonAsync(
            $"api/devices/sources/{activeSourceId}/canonical-commands", brightness);

        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        activePlugin.TypedCalls.Should().ContainSingle();
        activePlugin.TypedCalls[0].ExternalId.Should().Be("ext-active");
    }

    [Fact]
    public async Task Command_is_logged_with_its_device_source_id()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var (_, activeInstanceId) = await RegisterRecordingPluginAsync("fake-typed-active");
        var (_, standbyInstanceId) = await RegisterRecordingPluginAsync("fake-typed-standby");

        var (deviceId, _, standbySourceId) = await SeedTwoSourceLightAsync(
            activeInstanceId, standbyInstanceId,
            activeDescriptor: LightDescriptor(brightness: true),
            standbyDescriptor: LightDescriptor(brightness: true));

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Light, [DeviceCommandValue.Toggle("light.isOn", true)]);

        (await client.PostAsJsonAsync($"api/devices/sources/{standbySourceId}/canonical-commands", request))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync($"api/devices/{deviceId}/canonical-commands", request))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var logs = await dbContext.DeviceCommandLogs
            .AsNoTracking()
            .Where(entry => entry.LogicalDeviceId == deviceId)
            .OrderBy(entry => entry.CreatedAtUtc)
            .ToListAsync();

        logs.Should().HaveCount(2);
        logs.Should().ContainSingle(entry => entry.DeviceSourceId == standbySourceId)
            .Which.CommandName.Should().Be("light.isOn");
        logs.Should().ContainSingle(entry => entry.DeviceSourceId == null,
            "a logical command is failover-resolved and names no fixed physical device");
    }

    [Fact]
    public async Task Control_rename_and_delete_without_the_permission_are_403_problem_documents()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();

        var (_, instanceId) = await RegisterRecordingPluginAsync("fake-typed-active");
        var (_, sourceId) = await SeedSingleSourceLightAsync(instanceId);

        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.DevicesControl);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.DevicesManage);

        var command = new CanonicalDeviceCommandRequest(
            DeviceType.Light, [DeviceCommandValue.Toggle("light.isOn", true)]);

        await AssertForbiddenProblemAsync(await client.PostAsJsonAsync(
            $"api/devices/sources/{sourceId}/canonical-commands", command));
        await AssertForbiddenProblemAsync(await client.PostAsJsonAsync(
            $"api/devices/sources/{sourceId}/canonical-commands/by-value",
            new CanonicalCommandByValueRequest(new Dictionary<string, JsonElement>
            {
                ["light.isOn"] = JsonSerializer.SerializeToElement(true),
            })));
        await AssertForbiddenProblemAsync(await client.PostAsJsonAsync(
            $"api/devices/sources/{sourceId}/raw-properties",
            new RawPropertyWriteRequest(new Dictionary<string, JsonElement>
            {
                ["state"] = JsonSerializer.SerializeToElement("ON"),
            })));
        await AssertForbiddenProblemAsync(await client.PutAsJsonAsync(
            $"api/devices/sources/{sourceId}/name", new RenamePhysicalDeviceRequest("Nope")));
        await AssertForbiddenProblemAsync(await client.DeleteAsync($"api/devices/sources/{sourceId}"));

        TestAuthHandler.ExcludedPermissions.Clear();
        (await client.PutAsJsonAsync($"api/devices/sources/{sourceId}/name",
            new RenamePhysicalDeviceRequest("Yes"))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Denied_caller_gets_403_not_a_400_naming_the_capability_key()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var (plugin, instanceId) = await RegisterRecordingPluginAsync("fake-typed-active");
        var (deviceId, sourceId) = await SeedSingleSourceLightAsync(instanceId);

        var deniedUserId = await factory.CreateUserAsync("physical-denied-control", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = deniedUserId;

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(
                deniedUserId, deviceId, DeviceAccessOverrideMode.ViewOnly, factory.Clock.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        const string bogusKey = "light.thereIsNoSuchCapability";
        var response = await client.PostAsJsonAsync(
            $"api/devices/sources/{sourceId}/canonical-commands/by-value",
            new CanonicalCommandByValueRequest(new Dictionary<string, JsonElement>
            {
                [bogusKey] = JsonSerializer.SerializeToElement(true),
            }));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "an unauthorized caller must be denied before the key is ever looked up in the catalog");
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(bogusKey,
            "a 400 naming the key tells the caller whether it is a canonical capability of this device");
        plugin.TypedCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task Channel_index_is_validated_against_the_commanded_sources_own_gangs()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var (activePlugin, activeInstanceId) = await RegisterRecordingPluginAsync("fake-typed-active");
        var (standbyPlugin, standbyInstanceId) = await RegisterRecordingPluginAsync("fake-typed-standby");

        var (_, activeSourceId, standbySourceId) = await SeedTwoSourceSwitchAsync(
            activeInstanceId, standbyInstanceId, activeGangCount: 1, standbyGangCount: 3);

        var thirdGang = new CanonicalCommandByValueRequest(new Dictionary<string, JsonElement>
        {
            ["switch.channels[2].isOn"] = JsonSerializer.SerializeToElement(true),
        });

        var accepted = await client.PostAsJsonAsync(
            $"api/devices/sources/{standbySourceId}/canonical-commands/by-value", thirdGang);

        accepted.StatusCode.Should().Be(HttpStatusCode.OK,
            "gang 2 is a real gang of the 3-gang source this command names");
        standbyPlugin.TypedCalls.Should().ContainSingle();
        standbyPlugin.TypedCalls[0].ExternalId.Should().Be("ext-standby");
        standbyPlugin.TypedCalls[0].Command.Values.Should().ContainSingle(v => v.Key == "switch.channels[2].isOn");

        var rejected = await client.PostAsJsonAsync(
            $"api/devices/sources/{activeSourceId}/canonical-commands/by-value", thirdGang);

        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "gang 2 does not exist on the 1-gang source this command names");
        activePlugin.TypedCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task Hidden_override_refuses_the_physical_rename_and_delete_without_mutating_anything()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();

        var (_, instanceId) = await RegisterRecordingPluginAsync("fake-typed-active");
        var (deviceId, sourceId) = await SeedSingleSourceLightAsync(instanceId);

        var hiddenUserId = await factory.CreateUserAsync("physical-hidden-manage", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = hiddenUserId;

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(
                hiddenUserId, deviceId, DeviceAccessOverrideMode.Hidden, factory.Clock.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        var rename = await client.PutAsJsonAsync(
            $"api/devices/sources/{sourceId}/name", new RenamePhysicalDeviceRequest("Renamed by a hidden caller"));

        rename.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "the read side answers 404 for a device this caller may not see, and the write must match it");

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var source = await dbContext.DeviceSources.AsNoTracking().SingleAsync(s => s.Id == sourceId);
            source.FriendlyName.Should().BeNull("the rename must have been refused before it was committed");
        }

        var remove = await client.DeleteAsync($"api/devices/sources/{sourceId}");

        remove.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "a caller who cannot see the device must not be able to delete it either");

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            (await dbContext.DeviceSources.AsNoTracking().AnyAsync(s => s.Id == sourceId))
                .Should().BeTrue("the delete must have been refused before the row was removed");
        }
    }

    private static async Task AssertForbiddenProblemAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "an unregistered [Authorize] policy name answers 500 to everyone — see the test's comment");
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        var problem = await response.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Status.Should().Be(403);
    }

    private async Task<(RecordingTypedInputPlugin Plugin, Guid InstanceId)> RegisterRecordingPluginAsync(string pluginTypeId)
    {
        var instanceId = await factory.CreatePluginInstanceAsync(pluginTypeId, pluginTypeId);
        var plugin = new RecordingTypedInputPlugin();
        factory.Services.GetRequiredService<PluginInstanceManager>()
            .RegisterTestPlugin(instanceId, plugin, pluginTypeId);
        registeredPluginInstances.Add(instanceId);
        return (plugin, instanceId);
    }

    private async Task<(Guid DeviceId, Guid ActiveSourceId, Guid StandbySourceId)> SeedTwoSourceLightAsync(
        Guid activeInstanceId,
        Guid standbyInstanceId,
        CapabilityAvailabilityDescriptor activeDescriptor,
        CapabilityAvailabilityDescriptor standbyDescriptor)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = factory.Clock.UtcNow;

        var deviceId = Guid.NewGuid();
        var active = new DeviceSource(activeInstanceId, "ext-active", "Light", "v1", now);
        var standby = new DeviceSource(standbyInstanceId, "ext-standby", "Light", "v1", now);
        var device = new LogicalDevice(deviceId, "Light", "Kitchen light", null, active, now);
        device.AttachSource(standby, now);
        dbContext.LogicalDevices.Add(device);

        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(
            active.Id, null, now, now,
            SerializeCanonical(new LightDevice(deviceId, "ext-active", "Kitchen light", true, now, IsOn: false, Brightness: 10)),
            SerializeDescriptor(activeDescriptor)));
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(
            standby.Id, null, now, now,
            SerializeCanonical(new LightDevice(deviceId, "ext-standby", "Kitchen light", true, now, IsOn: false, Brightness: 90)),
            SerializeDescriptor(standbyDescriptor)));

        await dbContext.SaveChangesAsync();
        return (deviceId, active.Id, standby.Id);
    }

    private async Task<(Guid DeviceId, Guid SourceId)> SeedSingleSourceLightAsync(Guid instanceId)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = factory.Clock.UtcNow;

        var deviceId = Guid.NewGuid();
        var source = new DeviceSource(instanceId, "ext-only", "Light", "v1", now);
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Hallway light", null, source, now));
        dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, "state", "State", true, null));
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id, null, now, now,
            SerializeCanonical(new LightDevice(deviceId, "ext-only", "Hallway light", true, now, IsOn: false, Brightness: 10)),
            SerializeDescriptor(LightDescriptor(brightness: true))));

        await dbContext.SaveChangesAsync();
        return (deviceId, source.Id);
    }

    private async Task<(Guid DeviceId, Guid ActiveSourceId, Guid StandbySourceId)> SeedTwoSourceSwitchAsync(
        Guid activeInstanceId, Guid standbyInstanceId, int activeGangCount, int standbyGangCount)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = factory.Clock.UtcNow;

        var deviceId = Guid.NewGuid();
        var active = new DeviceSource(activeInstanceId, "ext-active", "Switch", "v1", now);
        var standby = new DeviceSource(standbyInstanceId, "ext-standby", "Switch", "v1", now);
        var device = new LogicalDevice(deviceId, "Switch", "Hall switch", null, active, now);
        device.AttachSource(standby, now);
        dbContext.LogicalDevices.Add(device);

        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(
            active.Id, null, now, now,
            SerializeCanonical(new SwitchDevice(
                deviceId, "ext-active", "Hall switch", true, now, Gangs(activeGangCount))),
            SerializeDescriptor(SwitchDescriptor(activeGangCount))));
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(
            standby.Id, null, now, now,
            SerializeCanonical(new SwitchDevice(
                deviceId, "ext-standby", "Hall switch", true, now, Gangs(standbyGangCount))),
            SerializeDescriptor(SwitchDescriptor(standbyGangCount))));

        await dbContext.SaveChangesAsync();
        return (deviceId, active.Id, standby.Id);
    }

    private static IReadOnlyList<SwitchChannel> Gangs(int count)
        => Enumerable.Range(0, count).Select(index => new SwitchChannel(index, false)).ToArray();

    private static CapabilityAvailabilityDescriptor LightDescriptor(bool brightness)
    {
        var capabilities = new List<CapabilityAvailability>
        {
            new("light.isOn", CapabilityKind.Toggle, Controllable: true, "Is on"),
        };
        if (brightness)
        {
            capabilities.Add(new CapabilityAvailability(
                "light.brightness", CapabilityKind.Number, Controllable: true, "Brightness",
                Unit: "percent", Min: 0, Max: 100));
        }

        return new CapabilityAvailabilityDescriptor(DeviceType.Light, capabilities);
    }

    private static CapabilityAvailabilityDescriptor SwitchDescriptor(int channelCount)
        => new(DeviceType.Switch,
        [
            new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: true, "Channels")
            {
                Channels = Enumerable.Range(0, channelCount)
                    .Select(index => new ChannelDeclaration(index, $"channel-{index}", $"Gang {index}"))
                    .ToArray(),
            },
        ]);

    private static JsonDocument SerializeCanonical(CanonicalDevice device)
        => JsonSerializer.SerializeToDocument(device, device.GetType(), CanonicalStateSerializerOptions);

    private static JsonDocument SerializeDescriptor(CapabilityAvailabilityDescriptor descriptor)
        => JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);

    private static readonly JsonSerializerOptions CanonicalStateSerializerOptions =
        new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };

    private sealed class RecordingTypedInputPlugin : IInputPlugin
    {
        public List<(string ExternalId, DeviceCommand Command)> TypedCalls { get; } = [];

        public List<(string ExternalId, string CommandName, string PayloadJson)> RawCalls { get; } = [];

        public bool SupportsTypedCommands => true;

        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
        {
            RawCalls.Add((deviceSourceId, commandName, payloadJson));
            return Task.CompletedTask;
        }

        public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
        {
            TypedCalls.Add((deviceSourceId, command));
            return Task.CompletedTask;
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() =>
            new(PluginHealthStatus.Healthy, "Recording typed input plugin.", DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
