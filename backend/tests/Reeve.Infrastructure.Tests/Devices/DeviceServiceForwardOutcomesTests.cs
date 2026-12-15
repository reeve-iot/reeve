using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.Canonical;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceServiceForwardOutcomesTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 9, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly IPluginInstanceManager manager = Substitute.For<IPluginInstanceManager>();
    private readonly IInputPlugin plugin = Substitute.For<IInputPlugin>();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly Guid userId = Guid.NewGuid();
    private readonly OwnedMeterFactory meters = new();
    private readonly DomainMetrics domainMetrics;
    private Guid deviceId;

    public DeviceServiceForwardOutcomesTests()
    {
        manager.GetInputPlugin(instanceId).Returns(plugin);
        manager.GetPluginTypeId(instanceId).Returns("test.plugin");
        plugin.SupportsTypedCommands.Returns(true);
        domainMetrics = new DomainMetrics(meters);
    }

    public void Dispose()
    {
        db.Dispose();
        meters.Dispose();
    }

    public static TheoryData<string> NothingRan => new()
    {
        "gone", "not-host", "host_fenced", "not-admitted", "build_mismatch", "forward_not_taken", "forward_too_large",
    };

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private sealed class OwnedMeterFactory : System.Diagnostics.Metrics.IMeterFactory
    {
        private readonly List<System.Diagnostics.Metrics.Meter> meters = [];

        public bool Owns(System.Diagnostics.Metrics.Instrument instrument)
        {
            lock (meters) return meters.Contains(instrument.Meter);
        }

        public System.Diagnostics.Metrics.Meter Create(System.Diagnostics.Metrics.MeterOptions options)
        {
            var meter = new System.Diagnostics.Metrics.Meter(options.Name, options.Version);
            lock (meters) meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            lock (meters)
            {
                foreach (var meter in meters)
                    meter.Dispose();
            }
        }
    }

    private DeviceService Service()
    {
        var authorization = new AuthorizationService(db, HomeConfigs.Over(db), new FixedClock(Now));
        var accessor = Substitute.For<ICurrentUserAccessor>();
        return new(db, new FixedClock(Now), manager, Substitute.For<IDeviceRealtimeNotifier>(),
            domainMetrics, Substitute.For<IAuditWriter>(),
            authorizationService: authorization,
            currentUserAccessor: accessor,
            accessContexts: TestAccessContexts.Create(db, new MemoryCache(new MemoryCacheOptions()), authorization, accessor),
            ptzQuietWindow: Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceService>.Instance,
            sessionLoss: TestSessionLoss.None(),
            poolHostRefusals: FixedPoolHostRefusals.Never());
    }

    private async Task SeedAsync()
    {
        var roleId = Guid.NewGuid();
        var permissionId = Guid.NewGuid();
        db.Users.Add(new User(userId, $"user-{userId:N}", "Test", null, UserStatus.Active, false));
        db.Roles.Add(new Role(roleId, $"role-{roleId:N}", "test", false));
        db.Permissions.Add(new Permission(permissionId, PermissionCodes.DevicesControl, PermissionCodes.DevicesControl, "test", false));
        db.RolePermissions.Add(new RolePermission(roleId, permissionId));
        db.UserRoles.Add(new UserRole(userId, roleId, Now));
        deviceId = Guid.NewGuid();
        var source = new DeviceSource(instanceId, "ext-1", "Lock", "1.0", Now);
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Lock", "Front door", roomId: null, source, Now));
        var descriptor = new CapabilityAvailabilityDescriptor(
            Reeve.Contracts.Devices.Canonical.DeviceType.Lock,
            [new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, true, "Lock state", AllowedTokens: ["locked", "unlocked"])]);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id, null, Now, Now, typedStateJson: null,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        db.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, "vendor.raw_mode", "Raw Mode", true, null));
        await db.SaveChangesAsync();
    }

    private Task<DeviceCommandResponse> SetRawAsync() => SetRawAsync(null);

    private async Task<DeviceCommandResponse> SetRawAsync(string? idempotencyKey)
    {
        using var value = JsonDocument.Parse("\"turbo\"");
        return await Service().SetRawPropertiesAsync(
            userId, deviceId, new Dictionary<string, JsonElement> { ["vendor.raw_mode"] = value.RootElement.Clone() }, CancellationToken.None, idempotencyKey);
    }

    private static System.Diagnostics.Metrics.MeterListener ListenForCommandResults(List<string> results, OwnedMeterFactory owner)
    {
        var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Name == "reeve_device_commands_total" && owner.Owns(instrument))
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "result")
                    lock (results) results.Add((string)tag.Value!);
            }
        });
        listener.Start();
        return listener;
    }

    private Task<DeviceCommandResponse> SendCanonicalAsync() =>
        Service().SendCanonicalCommandAsync(
            userId, deviceId, new CanonicalDeviceCommandRequest(Reeve.Contracts.Devices.Canonical.DeviceType.Lock, [DeviceCommandValue.Enum("lock.lockState", "locked")]));

    private void RawFails(Exception exception) =>
        plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(exception));

    private void CanonicalFails(Exception exception) =>
        plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<DeviceCommand>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(exception));

    [Theory]
    [MemberData(nameof(NothingRan))]
    public async Task A_raw_command_the_host_did_not_run_is_refused_as_an_invalid_command_with_the_forward_code(string code)
    {
        await SeedAsync();
        RawFails(new PooledPluginCallException(code, "nothing ran"));

        var thrown = await FluentActions.Awaiting(SetRawAsync).Should().ThrowAsync<InvalidDeviceCommandException>();

        (thrown.Which.Code, thrown.Which.Message).Should().Be((code, "nothing ran"));
        (await db.DeviceCommandLogs.AsNoTracking().SingleAsync()).Status.Should().Be(CommandExecutionStatus.Failed);
    }

    [Theory]
    [MemberData(nameof(NothingRan))]
    public async Task A_canonical_command_the_host_did_not_run_is_refused_as_an_invalid_command_with_the_forward_code(string code)
    {
        await SeedAsync();
        CanonicalFails(new PooledPluginCallException(code, "nothing ran"));

        var thrown = await FluentActions.Awaiting(SendCanonicalAsync).Should().ThrowAsync<InvalidDeviceCommandException>();

        (thrown.Which.Code, thrown.Which.Message).Should().Be((code, "nothing ran"));
        (await db.DeviceCommandLogs.AsNoTracking().SingleAsync()).Status.Should().Be(CommandExecutionStatus.Failed);
    }

    [Fact]
    public async Task A_canonical_command_a_pooled_plugin_refused_is_Failed_with_the_plugins_message_alone()
    {
        await SeedAsync();
        CanonicalFails(new PooledPluginCallException(
            Reeve.PluginHost.Protocol.Plugins.PluginCallCodes.PluginFailed,
            "The closure is latched. Nothing was sent.",
            new Dictionary<string, string> { [Reeve.PluginHost.Protocol.Plugins.PluginCallData.ExceptionType] = "MatterCommandNotTranslatableException" }));

        var response = await SendCanonicalAsync();

        response.Status.Should().Be(CommandExecutionStatus.Failed.ToString());
        response.FailureReason.Should().Be("The closure is latched. Nothing was sent.");
    }

    [Fact]
    public async Task A_canonical_command_an_in_process_plugin_refused_is_Failed_with_its_message()
    {
        await SeedAsync();
        CanonicalFails(new InvalidOperationException("The lock is jammed."));

        var response = await SendCanonicalAsync();

        response.Status.Should().Be(CommandExecutionStatus.Failed.ToString());
        response.FailureReason.Should().Be("The lock is jammed.");
    }

    [Fact]
    public async Task A_forward_that_failed_is_a_timed_out_command_because_it_may_have_run()
    {
        await SeedAsync();
        RawFails(new PooledPluginCallException("forward_failed", "the relay failed"));

        await FluentActions.Awaiting(SetRawAsync).Should().ThrowAsync<DeviceCommandTimeoutException>();

        (await db.DeviceCommandLogs.AsNoTracking().SingleAsync()).Status.Should().Be(CommandExecutionStatus.TimedOut);
    }

    [Fact]
    public async Task A_forward_that_failed_counts_as_a_timeout_and_a_replay_answers_the_timeout_again_without_resending()
    {
        await SeedAsync();
        RawFails(new PooledPluginCallException("forward_failed", "the relay failed"));
        var results = new List<string>();
        using var listener = ListenForCommandResults(results, meters);
        using var otherMeters = new OwnedMeterFactory();
        new DomainMetrics(otherMeters).RecordDeviceCommand("another.plugin", "success");

        await FluentActions.Awaiting(() => SetRawAsync("k1")).Should().ThrowAsync<DeviceCommandTimeoutException>();
        await FluentActions.Awaiting(() => SetRawAsync("k1")).Should().ThrowAsync<DeviceCommandTimeoutException>();

        lock (results)
        {
            results.Should().Equal("timeout");
        }

        await plugin.ReceivedWithAnyArgs(1).SendDeviceCommandAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task A_canonical_command_whose_forward_failed_is_a_timed_out_command_because_it_may_have_run()
    {
        await SeedAsync();
        CanonicalFails(new PooledPluginCallException("forward_failed", "the relay failed"));

        await FluentActions.Awaiting(SendCanonicalAsync).Should().ThrowAsync<DeviceCommandTimeoutException>();

        (await db.DeviceCommandLogs.AsNoTracking().SingleAsync()).Status.Should().Be(CommandExecutionStatus.TimedOut);
    }

    [Fact]
    public async Task A_forward_that_is_not_confirmed_is_a_timed_out_command_like_a_local_pool_timeout()
    {
        await SeedAsync();
        RawFails(new TimeoutException("forward unconfirmed"));

        await FluentActions.Awaiting(SetRawAsync).Should().ThrowAsync<DeviceCommandTimeoutException>();

        (await db.DeviceCommandLogs.AsNoTracking().SingleAsync()).Status.Should().Be(CommandExecutionStatus.TimedOut);
    }
}
