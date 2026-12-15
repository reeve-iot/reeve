using System.Diagnostics.Metrics;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceServiceCommandFaultTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 9, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        public Meter Create(MeterOptions options) => new(options.Name, options.Version);
        public void Dispose() { }
    }

    private readonly ReeveDbContext _db;
    private readonly IPluginInstanceManager _pluginManager = Substitute.For<IPluginInstanceManager>();
    private readonly IInputPlugin _plugin = Substitute.For<IInputPlugin>();
    private readonly Guid _instanceId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private Guid _deviceId;

    public DeviceServiceCommandFaultTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new ReeveDbContext(options);

        _pluginManager.GetInputPlugin(_instanceId).Returns(_plugin);
        _pluginManager.GetPluginTypeId(_instanceId).Returns("test.plugin");
    }

    public void Dispose() => _db.Dispose();

    private DeviceService CreateService()
    {
        var authorizationService = new AuthorizationService(_db, HomeConfigs.Over(_db), new FixedClock(Now));
        var accessor = Substitute.For<ICurrentUserAccessor>();
        return new(_db, new FixedClock(Now), _pluginManager, Substitute.For<IDeviceRealtimeNotifier>(),
            new DomainMetrics(new NoOpMeterFactory()), Substitute.For<IAuditWriter>(),
            authorizationService: authorizationService,
            currentUserAccessor: accessor,
            accessContexts: TestAccessContexts.Create(_db, new MemoryCache(new MemoryCacheOptions()), authorizationService, accessor),
            ptzQuietWindow: Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceService>.Instance,
            sessionLoss: TestSessionLoss.None(),
            poolHostRefusals: FixedPoolHostRefusals.Never());
    }

    private async Task SeedControllableDeviceAsync()
    {
        var roleId = Guid.NewGuid();
        var permId = Guid.NewGuid();
        _db.Users.Add(new User(_userId, $"user-{_userId:N}", "Test", null, UserStatus.Active, false));
        _db.Roles.Add(new Role(roleId, $"role-{roleId:N}", "test", false));
        _db.Permissions.Add(new Permission(permId, PermissionCodes.DevicesControl, PermissionCodes.DevicesControl, "test", false));
        _db.RolePermissions.Add(new RolePermission(roleId, permId));
        _db.UserRoles.Add(new UserRole(_userId, roleId, Now));

        _deviceId = Guid.NewGuid();
        var source = new DeviceSource(_instanceId, "ext-1", "Switch", "1.0", Now);
        var device = new LogicalDevice(_deviceId, "Switch", "Wall switch", roomId: null, source, Now);
        _db.LogicalDevices.Add(device);
        _db.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), _deviceId, "vendor.raw_mode", "Raw Mode", true, null));
        await _db.SaveChangesAsync();
    }

    private async Task<DeviceCommandResponse> SetRawAsync(string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        using var rawValue = JsonDocument.Parse("\"turbo\"");
        return await CreateService().SetRawPropertiesAsync(
            _userId,
            _deviceId,
            new Dictionary<string, JsonElement> { ["vendor.raw_mode"] = rawValue.RootElement.Clone() },
            cancellationToken,
            idempotencyKey);
    }

    [Fact]
    public async Task SetRawPropertiesAsync_propagates_an_infrastructure_fault_instead_of_returning_Failed()
    {
        await SeedControllableDeviceAsync();

        _plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new OperationCanceledException("request cancelled")));

        var act = async () => await SetRawAsync();

        await act.Should().ThrowAsync<OperationCanceledException>();

        var log = await _db.DeviceCommandLogs.AsNoTracking().SingleAsync(l => l.LogicalDeviceId == _deviceId);
        log.Status.Should().NotBe(CommandExecutionStatus.Accepted);
    }

    [Fact]
    public async Task SetRawPropertiesAsync_surfaces_an_adapter_timeout_as_a_typed_gateway_timeout_not_a_bare_500()
    {
        await SeedControllableDeviceAsync();

        _plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new TimeoutException("The adapter did not respond to 'matter.cluster.invoke' within 30s.")));

        var act = async () => await SetRawAsync();

        var thrown = await act.Should().ThrowAsync<DeviceCommandTimeoutException>();
        thrown.Which.DeviceId.Should().Be(_deviceId);
        thrown.Which.PluginTypeId.Should().Be("test.plugin");
        thrown.Which.InnerException.Should().BeOfType<TimeoutException>("the adapter's own message must stay diagnosable");

        var log = await _db.DeviceCommandLogs.AsNoTracking().SingleAsync(l => l.LogicalDeviceId == _deviceId);
        log.Status.Should().Be(CommandExecutionStatus.TimedOut);
        log.FailureReason.Should().Contain("did not respond in time");
    }

    [Fact]
    public async Task SetRawPropertiesAsync_surfaces_an_http_client_timeout_as_a_typed_gateway_timeout()
    {
        await SeedControllableDeviceAsync();

        _plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException("timed out"))));

        var act = async () => await SetRawAsync();

        var thrown = await act.Should().ThrowAsync<DeviceCommandTimeoutException>();
        thrown.Which.DeviceId.Should().Be(_deviceId);
        var log = await _db.DeviceCommandLogs.AsNoTracking().SingleAsync(l => l.LogicalDeviceId == _deviceId);
        log.Status.Should().Be(CommandExecutionStatus.TimedOut);
    }

    [Fact]
    public async Task SetRawPropertiesAsync_keeps_a_caller_cancellation_an_OperationCanceledException_even_with_a_timeout_inside()
    {
        await SeedControllableDeviceAsync();

        using var cts = new CancellationTokenSource();
        _plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cts.Cancel();
                return Task.FromException(new TaskCanceledException("cancelled", new TimeoutException("timed out")));
            });

        var act = async () => await SetRawAsync(cancellationToken: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task SetRawPropertiesAsync_records_and_returns_Failed_for_a_plugin_dispatch_failure()
    {
        await SeedControllableDeviceAsync();

        _plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("vendor rejected the command")));

        var response = await SetRawAsync();

        response.Status.Should().Be(CommandExecutionStatus.Failed.ToString());
        var log = await _db.DeviceCommandLogs.AsNoTracking().SingleAsync(l => l.LogicalDeviceId == _deviceId);
        log.Status.Should().Be(CommandExecutionStatus.Failed);
        log.FailureReason.Should().Contain("vendor rejected the command");
    }

    [Fact]
    public async Task SetRawPropertiesAsync_reports_a_pooled_plugin_refusal_as_the_plugins_message_alone()
    {
        await SeedControllableDeviceAsync();
        var refusal = new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginCallException(
            Reeve.PluginHost.Protocol.Plugins.PluginCallCodes.PluginFailed,
            "The closure is latched. Nothing was sent.",
            new Dictionary<string, string> { [Reeve.PluginHost.Protocol.Plugins.PluginCallData.ExceptionType] = "MatterCommandNotTranslatableException" });
        _plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(refusal));

        var response = await SetRawAsync();

        response.Status.Should().Be(CommandExecutionStatus.Failed.ToString());
        response.FailureReason.Should().Be("The closure is latched. Nothing was sent.");
    }

    [Fact]
    public async Task A_device_whose_every_source_is_offline_is_refused_as_offline_on_both_command_paths()
    {
        await SeedControllableDeviceAsync();
        var device = await _db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == _deviceId);
        device.RecordSourceHealth(device.Sources.Single().Id, SourceHealth.Offline, Now);
        await _db.SaveChangesAsync();

        var raw = async () => await SetRawAsync();
        var canonical = async () => await CreateService().SendCanonicalCommandAsync(_userId, _deviceId,
            new CanonicalDeviceCommandRequest(Reeve.Contracts.Devices.Canonical.DeviceType.Switch, [DeviceCommandValue.Toggle("switch.isOn", true)]));

        (await raw.Should().ThrowAsync<DeviceOfflineCommandException>()).Which.Message.Should().Contain("offline");
        await canonical.Should().ThrowAsync<DeviceOfflineCommandException>();
        await _plugin.DidNotReceiveWithAnyArgs().SendDeviceCommandAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task A_replayed_timeout_answers_the_timeout_again_without_resending()
    {
        await SeedControllableDeviceAsync();
        _plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new TimeoutException("no answer")));

        await FluentActions.Awaiting(() => SetRawAsync(idempotencyKey: "k1")).Should().ThrowAsync<DeviceCommandTimeoutException>();
        await FluentActions.Awaiting(() => SetRawAsync(idempotencyKey: "k1")).Should().ThrowAsync<DeviceCommandTimeoutException>(
            "the outcome is still unknown; a replay must not call it not delivered");

        await _plugin.ReceivedWithAnyArgs(1).SendDeviceCommandAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task A_replayed_refusal_answers_the_refusal_again()
    {
        await SeedControllableDeviceAsync();
        var device = await _db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == _deviceId);
        device.RecordSourceHealth(device.Sources.Single().Id, SourceHealth.Offline, Now);
        await _db.SaveChangesAsync();

        await FluentActions.Awaiting(() => SetRawAsync(idempotencyKey: "k1")).Should().ThrowAsync<DeviceOfflineCommandException>();
        await FluentActions.Awaiting(() => SetRawAsync(idempotencyKey: "k1")).Should().ThrowAsync<DeviceOfflineCommandException>();
    }

    [Fact]
    public async Task A_replayed_plugin_failure_returns_the_same_Failed_entry_without_resending()
    {
        await SeedControllableDeviceAsync();
        _plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("vendor rejected the command")));

        var first = await SetRawAsync(idempotencyKey: "k1");
        var replay = await SetRawAsync(idempotencyKey: "k1");

        replay.CommandLogId.Should().Be(first.CommandLogId);
        replay.Status.Should().Be(CommandExecutionStatus.Failed.ToString());
        await _plugin.ReceivedWithAnyArgs(1).SendDeviceCommandAsync(default!, default!, default!, default);
    }
}
