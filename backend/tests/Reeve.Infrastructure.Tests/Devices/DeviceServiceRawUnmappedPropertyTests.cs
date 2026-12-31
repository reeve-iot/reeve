using System.Diagnostics.Metrics;
using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Telemetry;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Serialization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using Reeve.Tests.Shared;
using LightDevice = Reeve.Contracts.Devices.Canonical.LightDevice;
using UnmappedPropertyValueType = Reeve.Contracts.Devices.Canonical.UnmappedPropertyValueType;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceServiceRawUnmappedPropertyTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);
    private readonly Guid userId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly RecordingRawPlugin plugin = new();

    public void Dispose() => db.Dispose();

    [Theory]
    [InlineData("vendor_mode", true)]
    [InlineData("vendor_firmware", false)]
    [InlineData("vendor_undeclared", false)]
    public async Task A_raw_write_on_the_device_admits_only_a_declared_writable_unmapped_key(string key, bool admitted)
    {
        await SeedControllerAsync();
        var deviceId = await SeedLightWithUnmappedPropertiesAsync();
        ForgetLoadedDevices();
        using var value = JsonDocument.Parse("\"turbo\"");

        var write = async () => await CreateService().SetRawPropertiesAsync(
            userId, deviceId, new Dictionary<string, JsonElement> { [key] = value.RootElement.Clone() });

        if (admitted)
        {
            await write.Should().NotThrowAsync();
            plugin.ReceivedCommandNames.Should().ContainSingle().Which.Should().Be(key);
        }
        else
        {
            await write.Should().ThrowAsync<InvalidDeviceCommandException>().WithMessage($"*{key}*");
            plugin.ReceivedCommandNames.Should().BeEmpty();
        }
    }

    private void ForgetLoadedDevices()
    {
        foreach (var entry in db.ChangeTracker.Entries()
                     .Where(entry => entry.Entity is LogicalDevice or DeviceSource or DeviceCurrentState or DeviceCapability)
                     .ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    private DeviceService CreateService()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(instanceId).Returns(plugin);
        manager.GetPluginTypeId(instanceId).Returns("test.plugin");
        var authorization = new AuthorizationService(db, AccessViews.Over(db), HomeConfigs.Over(db), clock);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns((ClaimsPrincipal?)null);
        return new DeviceService(
            db,
            clock,
            manager,
            Substitute.For<IDeviceRealtimeNotifier>(),
            new DomainMetrics(new NoOpMeterFactory()),
            RecordingCommandLogStore.Discarding(),
            authorizationService: authorization,
            currentUserAccessor: accessor,
            accessContexts: TestAccessContexts.Create(db, authorization, accessor),
            ptzQuietWindow: Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: NullLogger<DeviceService>.Instance,
            sessionLoss: TestSessionLoss.None(),
            liveStates: new FakeLiveDeviceStates(),
            pluginConfig: PluginViews.Over(db));
    }

    private async Task SeedControllerAsync()
    {
        var roleId = Guid.NewGuid();
        db.Users.Add(new User(userId, $"user-{userId:N}", "Controller", null, UserStatus.Active, false));
        db.Roles.Add(new Role(roleId, $"role-{roleId:N}", "controller", false));
        foreach (var code in new[] { PermissionCodes.DevicesView, PermissionCodes.DevicesControl })
        {
            var permissionId = Guid.NewGuid();
            db.Permissions.Add(new Permission(permissionId, code, code, "test", false));
            db.RolePermissions.Add(new RolePermission(roleId, permissionId));
        }

        db.UserRoles.Add(new UserRole(userId, roleId, Now));
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedLightWithUnmappedPropertiesAsync()
    {
        var deviceId = Guid.NewGuid();
        var source = new DeviceSource(instanceId, $"ext-{deviceId:N}", "Light", "1.0", Now);
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Vendor Lamp", roomId: null, source, Now));
        db.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, "light.isOn", "On", true, null));
        var canonical = new LightDevice(deviceId, source.ExternalId, "Vendor Lamp", Online: true, LastUpdateUtc: Now, IsOn: true,
            UnmappedProperties:
            [
                new CanonicalUnmappedProperty("vendor_mode", UnmappedPropertyValueType.String, "eco", Writable: true),
                new CanonicalUnmappedProperty("vendor_firmware", UnmappedPropertyValueType.String, "1.2.3", Writable: false),
            ]);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id, rawPayloadJson: null, Now, Now,
            typedStateJson: JsonSerializer.SerializeToDocument(canonical, JsonSerializerOptionsDefaults.CanonicalWire)));
        await db.SaveChangesAsync();
        return deviceId;
    }

    private sealed class RecordingRawPlugin : IInputPlugin
    {
        public List<string> ReceivedCommandNames { get; } = [];

        public bool SupportsTypedCommands => false;

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
        {
            ReceivedCommandNames.Add(commandName);
            return Task.CompletedTask;
        }

        public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A raw write must not route through the typed overload.");

        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, Now);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        public Meter Create(MeterOptions options) => new(options.Name, options.Version);
        public void Dispose() { }
    }
}
