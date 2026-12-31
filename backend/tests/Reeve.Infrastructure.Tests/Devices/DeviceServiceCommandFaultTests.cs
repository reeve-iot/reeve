using System.Diagnostics.Metrics;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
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
using Reeve.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;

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
    private readonly FakeLiveDeviceStates _liveStates = new();
    private readonly RecordingCommandLogStore _commandLogStore = new();
    private readonly Reeve.Infrastructure.Devices.CommandLog.CommandLogWriter _commandLog;
    private readonly IDeviceRealtimeNotifier _notifier = Substitute.For<IDeviceRealtimeNotifier>();
    private readonly Microsoft.Extensions.Logging.ILogger<DeviceService> _logger =
        Substitute.For<Microsoft.Extensions.Logging.ILogger<DeviceService>>();
    private Guid _deviceId;

    public DeviceServiceCommandFaultTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new ReeveDbContext(options);

        _pluginManager.GetInputPlugin(_instanceId).Returns(_plugin);
        _pluginManager.GetPluginTypeId(_instanceId).Returns("test.plugin");
        _commandLog = _commandLogStore.Writer();
    }

    public void Dispose()
    {
        _commandLog.Dispose();
        _db.Dispose();
    }

    private DeviceService CreateService()
    {
        var authorizationService = new AuthorizationService(_db, AccessViews.Over(_db), HomeConfigs.Over(_db), new FixedClock(Now));
        var accessor = Substitute.For<ICurrentUserAccessor>();
        return new(_db, new FixedClock(Now), _pluginManager, _notifier,
            new DomainMetrics(new NoOpMeterFactory()), _commandLog,
            authorizationService: authorizationService,
            currentUserAccessor: accessor,
            accessContexts: TestAccessContexts.Create(_db, authorizationService, accessor),
            ptzQuietWindow: Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: _logger,
            sessionLoss: TestSessionLoss.None(),
            liveStates: _liveStates,
            pluginConfig: PluginViews.Over(_db));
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

    private async Task<DeviceCommandResponse> SetRawAsync(CancellationToken cancellationToken = default)
    {
        using var rawValue = JsonDocument.Parse("\"turbo\"");
        return await CreateService().SetRawPropertiesAsync(
            _userId,
            _deviceId,
            new Dictionary<string, JsonElement> { ["vendor.raw_mode"] = rawValue.RootElement.Clone() },
            cancellationToken);
    }

    [Fact]
    public async Task SetRawPropertiesAsync_propagates_an_infrastructure_fault_instead_of_returning_Failed()
    {
        await SeedControllableDeviceAsync();

        _plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new OperationCanceledException("request cancelled")));

        var act = async () => await SetRawAsync();

        await act.Should().ThrowAsync<OperationCanceledException>();

        var log = await StoredAsync();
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

        var log = await StoredAsync();
        log.Status.Should().Be(CommandExecutionStatus.TimedOut);
        log.FailureReason.Should().Contain("did not respond in time").And.Contain("may still have been carried out");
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
        var log = await StoredAsync();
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
        var log = await StoredAsync();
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
    public async Task An_accepted_command_stays_accepted_and_is_logged_when_it_cannot_be_reported()
    {
        await SeedSwitchableDeviceAsync();
        _liveStates.Failure = new InvalidOperationException("no silo");

        var response = await SwitchOnAsync();

        response.Status.Should().Be(CommandExecutionStatus.Accepted.ToString());
        var log = await StoredAsync();
        log.Status.Should().Be(CommandExecutionStatus.Accepted);
        _logger.ReceivedCalls()
            .Where(call => call.GetArguments() is [Microsoft.Extensions.Logging.LogLevel.Warning, ..])
            .Should().HaveCount(2);
    }

    private async Task<DeviceCommandLog> StoredAsync()
    {
        await _commandLog.FlushAsync(CancellationToken.None);
        return _commandLogStore.Rows.Single(row => row.LogicalDeviceId == _deviceId);
    }

    public enum PluginAnswer { Accepts, RefusesAsInvalid, HasNoTypedCommands, TimesOut, Fails, IsCancelled, LosesTheDatabase }

    [Theory]
    [InlineData(PluginAnswer.Accepts, CommandExecutionStatus.Accepted, null, true, null)]
    [InlineData(PluginAnswer.RefusesAsInvalid, CommandExecutionStatus.Failed, "The value is not valid.", false, typeof(InvalidDeviceCommandException))]
    [InlineData(PluginAnswer.HasNoTypedCommands, CommandExecutionStatus.Failed, "*", false, typeof(TypedCommandsNotSupportedException))]
    [InlineData(PluginAnswer.TimesOut, CommandExecutionStatus.TimedOut, "*did not respond in time*", true, typeof(DeviceCommandTimeoutException))]
    [InlineData(PluginAnswer.Fails, CommandExecutionStatus.Failed, "The vendor rejected the command.", true, null)]
    [InlineData(PluginAnswer.IsCancelled, CommandExecutionStatus.TimedOut, DeviceCommandLog.InterruptedReason, false, typeof(OperationCanceledException))]
    [InlineData(PluginAnswer.LosesTheDatabase, CommandExecutionStatus.TimedOut, DeviceCommandLog.InterruptedReason, false, typeof(DbUpdateException))]
    public async Task Each_outcome_queues_its_row_tells_the_grain_before_anyone_and_answers_the_caller(
        PluginAnswer answer, CommandExecutionStatus status, string? reason, bool announced, Type? thrown)
    {
        await SeedSwitchableDeviceAsync();
        Answer(answer);
        var toldWhenAnnounced = new List<int>();
        _notifier.NotifyDeviceCommandStatusChangedAsync(Arg.Any<DeviceCommandStatusChangedEvent>(), _userId, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                toldWhenAnnounced.Add(_liveStates.Finished.Count);
                return Task.CompletedTask;
            });

        DeviceCommandResponse? response = null;
        var exception = await Record.ExceptionAsync(async () => response = await SwitchOnAsync());

        (exception?.GetType()).Should().Be(thrown);
        var row = await StoredAsync();
        row.Status.Should().Be(status);
        if (reason is null)
        {
            row.FailureReason.Should().BeNull();
        }
        else
        {
            row.FailureReason.Should().Match(reason);
        }

        var finished = _liveStates.Finished.Should().ContainSingle().Which.Command;
        finished.Id.Should().Be(row.Id);
        finished.Status.Should().Be(status);
        finished.RequestedByUserId.Should().Be(_userId);
        _liveStates.Accepted.Should().HaveCount(answer == PluginAnswer.Accepts ? 1 : 0);
        toldWhenAnnounced.Should().Equal(announced ? [1] : []);
        (response?.Status).Should().Be(thrown is null ? status.ToString() : null);
    }

    private void Answer(PluginAnswer answer)
    {
        _plugin.SupportsTypedCommands.Returns(answer != PluginAnswer.HasNoTypedCommands);
        Exception? fault = answer switch
        {
            PluginAnswer.RefusesAsInvalid => new InvalidDeviceCommandException("The value is not valid."),
            PluginAnswer.TimesOut => new TimeoutException("The adapter did not respond."),
            PluginAnswer.Fails => new InvalidOperationException("The vendor rejected the command."),
            PluginAnswer.IsCancelled => new OperationCanceledException("The run was cancelled."),
            PluginAnswer.LosesTheDatabase => new DbUpdateException("The database is gone."),
            _ => null,
        };
        if (fault is not null)
        {
            PluginFailsWith(fault);
        }
    }

    private async Task SeedSwitchableDeviceAsync()
    {
        await SeedControllableDeviceAsync();
        var device = await _db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == _deviceId);
        _db.DeviceCurrentStates.Add(new DeviceCurrentState(
            device.Sources.Single().Id, null, Now, Now,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
                new CapabilityAvailabilityDescriptor(
                    Reeve.Contracts.Devices.Canonical.DeviceType.Switch,
                    [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
                    {
                        Channels = [new ChannelDeclaration(0, null, "Main")],
                    }]),
                CapabilityDescriptorSerialization.Options)));
        await _db.SaveChangesAsync();
        _plugin.SupportsTypedCommands.Returns(true);
    }

    private Task<DeviceCommandResponse> SwitchOnAsync() =>
        CreateService().SendCanonicalCommandAsync(_userId, _deviceId,
            new CanonicalDeviceCommandRequest(Reeve.Contracts.Devices.Canonical.DeviceType.Switch, [DeviceCommandValue.Toggle("switch.channels[0].isOn", true)]));

    private void PluginFailsWith(Exception exception) =>
        _plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<DeviceCommand>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(exception));

    [Fact]
    public async Task An_accepted_command_is_reported_with_its_logged_payload_and_issue_time()
    {
        await SeedSwitchableDeviceAsync();

        await SwitchOnAsync();

        var log = await StoredAsync();
        var reported = _liveStates.Accepted.Should().ContainSingle().Which;
        reported.LogicalDeviceId.Should().Be(_deviceId);
        reported.Command.PayloadJson.Should().Be(log.PayloadJson);
        reported.Command.IssuedAtUtc.Should().Be(log.CreatedAtUtc);
    }

    [Fact]
    public async Task The_accepted_command_is_reported_while_the_finished_report_is_still_unanswered()
    {
        await SeedSwitchableDeviceAsync();
        var finishing = new TaskCompletionSource();
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _liveStates.Finishing = () => finishing.Task;
        _liveStates.Accepting = accepted.SetResult;

        var sending = SwitchOnAsync();
        await accepted.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        sending.IsCompleted.Should().BeFalse();
        finishing.SetResult();
        (await sending).Status.Should().Be(CommandExecutionStatus.Accepted.ToString());
    }

    [Fact]
    public async Task A_command_the_plugin_refuses_is_not_reported()
    {
        await SeedSwitchableDeviceAsync();
        PluginFailsWith(new InvalidOperationException("vendor rejected the command"));

        var response = await SwitchOnAsync();

        response.Status.Should().Be(CommandExecutionStatus.Failed.ToString());
        _liveStates.Accepted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_that_times_out_is_not_reported()
    {
        await SeedSwitchableDeviceAsync();
        PluginFailsWith(new TimeoutException("The adapter did not respond."));

        var act = async () => await SwitchOnAsync();

        await act.Should().ThrowAsync<DeviceCommandTimeoutException>();
        _liveStates.Accepted.Should().BeEmpty();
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
}
