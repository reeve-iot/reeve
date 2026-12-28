using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceServiceCommandLogTrackingTests
{
    private const int CommandCount = 3;

    public enum CommandPath { Raw, Canonical }

    public enum PluginAnswer { Accepts, RefusesAsInvalid, TimesOut, Fails, IsCancelled }

    [Theory]
    [InlineData(CommandPath.Raw, PluginAnswer.Accepts, null, CommandExecutionStatus.Accepted)]
    [InlineData(CommandPath.Raw, PluginAnswer.RefusesAsInvalid, typeof(InvalidDeviceCommandException), CommandExecutionStatus.Failed)]
    [InlineData(CommandPath.Raw, PluginAnswer.TimesOut, typeof(DeviceCommandTimeoutException), CommandExecutionStatus.TimedOut)]
    [InlineData(CommandPath.Raw, PluginAnswer.Fails, null, CommandExecutionStatus.Failed)]
    [InlineData(CommandPath.Raw, PluginAnswer.IsCancelled, typeof(OperationCanceledException), CommandExecutionStatus.Pending)]
    [InlineData(CommandPath.Canonical, PluginAnswer.Accepts, null, CommandExecutionStatus.Accepted)]
    [InlineData(CommandPath.Canonical, PluginAnswer.RefusesAsInvalid, typeof(InvalidDeviceCommandException), CommandExecutionStatus.Failed)]
    [InlineData(CommandPath.Canonical, PluginAnswer.TimesOut, typeof(DeviceCommandTimeoutException), CommandExecutionStatus.TimedOut)]
    [InlineData(CommandPath.Canonical, PluginAnswer.Fails, null, CommandExecutionStatus.Failed)]
    [InlineData(CommandPath.Canonical, PluginAnswer.IsCancelled, typeof(OperationCanceledException), CommandExecutionStatus.Pending)]
    public async Task Commands_through_one_context_leave_no_command_log_in_it_and_keep_their_status_in_the_database(
        CommandPath path, PluginAnswer answer, Type? expectedException, CommandExecutionStatus expectedStatus)
    {
        using var dbContext = TestDbContextFactory.Create($"command_log_tracking_{path}_{answer}");
        var home = Arrange(dbContext, supportsTypedCommands: true, () => Answer(answer));

        await SendCommandsAsync(home, path, expectedException);

        await AssertStoredButNotHeldAsync(dbContext, expectedStatus);
    }

    [Fact]
    public async Task Typed_commands_a_plugin_does_not_support_leave_no_command_log_in_the_context()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Typed_commands_a_plugin_does_not_support_leave_no_command_log_in_the_context));
        var home = Arrange(dbContext, supportsTypedCommands: false, () => Task.CompletedTask);

        await SendCommandsAsync(home, CommandPath.Canonical, typeof(TypedCommandsNotSupportedException));

        await AssertStoredButNotHeldAsync(dbContext, CommandExecutionStatus.Failed);
    }

    [Theory]
    [InlineData(CommandPath.Raw)]
    [InlineData(CommandPath.Canonical)]
    public async Task A_command_whose_status_cannot_be_saved_does_not_fail_the_next_command_of_the_same_context(CommandPath path)
    {
        using var dbContext = TestDbContextFactory.Create($"command_log_tracking_removed_{path}");
        var removeLog = true;
        var home = Arrange(dbContext, supportsTypedCommands: true, async () =>
        {
            if (removeLog)
            {
                await dbContext.DeviceCommandLogs.ExecuteDeleteAsync();
            }
        });
        await home.Invoking(item => SendAsync(item, path)).Should().ThrowAsync<DbUpdateConcurrencyException>();
        removeLog = false;

        var response = await SendAsync(home, path);

        response.Status.Should().Be(nameof(CommandExecutionStatus.Accepted));
    }

    [Theory]
    [InlineData(CommandPath.Raw, true)]
    [InlineData(CommandPath.Raw, false)]
    [InlineData(CommandPath.Canonical, true)]
    [InlineData(CommandPath.Canonical, false)]
    public async Task A_command_refused_with_a_reason_longer_than_its_column_is_stored_as_failed_with_the_cut_reason(
        CommandPath path, bool refusedAsInvalid)
    {
        using var dbContext = TestDbContextFactory.Create($"command_log_long_reason_{path}_{refusedAsInvalid}");
        var reason = new string('a', 600);
        var home = Arrange(dbContext, supportsTypedCommands: true, () => Task.FromException(refusedAsInvalid
            ? new InvalidDeviceCommandException(reason)
            : new InvalidOperationException(reason)));

        var thrown = await Record.ExceptionAsync(() => SendAsync(home, path));

        (thrown?.GetType()).Should().Be(refusedAsInvalid ? typeof(InvalidDeviceCommandException) : null);
        var stored = await dbContext.DeviceCommandLogs.AsNoTracking().SingleAsync();
        stored.Status.Should().Be(CommandExecutionStatus.Failed);
        stored.FailureReason.Should().Be(new string('a', DeviceCommandLog.MaxFailureReasonLength));
    }

    private static async Task SendCommandsAsync(Home home, CommandPath path, Type? expectedException)
    {
        for (var sent = 0; sent < CommandCount; sent++)
        {
            var thrown = await Record.ExceptionAsync(() => SendAsync(home, path));
            (thrown?.GetType()).Should().Be(expectedException);
        }
    }

    private static async Task AssertStoredButNotHeldAsync(ReeveDbContext dbContext, CommandExecutionStatus expectedStatus)
    {
        dbContext.ChangeTracker.Entries<DeviceCommandLog>().Should().BeEmpty();
        dbContext.ChangeTracker.Entries()
            .SelectMany(entry => entry.Collections)
            .SelectMany(collection => collection.CurrentValue?.Cast<object>() ?? [])
            .OfType<DeviceCommandLog>()
            .Should().BeEmpty();

        var stored = await dbContext.DeviceCommandLogs.AsNoTracking().Select(log => log.Status).ToListAsync();
        stored.Should().Equal(Enumerable.Repeat(expectedStatus, CommandCount));
    }

    private static Task<DeviceCommandResponse> SendAsync(Home home, CommandPath path) => path == CommandPath.Raw
        ? home.Service.SetRawPropertiesAsync(home.UserId, home.DeviceId,
            new Dictionary<string, JsonElement> { ["vendor.raw_mode"] = JsonSerializer.SerializeToElement("turbo") })
        : home.Service.SendCanonicalCommandAsync(home.UserId, home.DeviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Lock, [DeviceCommandValue.Enum("lock.lockState", "locked")]));

    private static Task Answer(PluginAnswer answer) => answer switch
    {
        PluginAnswer.Accepts => Task.CompletedTask,
        PluginAnswer.RefusesAsInvalid => Task.FromException(new InvalidDeviceCommandException("The value is not valid.")),
        PluginAnswer.TimesOut => Task.FromException(new TimeoutException("The adapter did not respond.")),
        PluginAnswer.Fails => Task.FromException(new InvalidOperationException("The vendor rejected the command.")),
        PluginAnswer.IsCancelled => Task.FromException(new OperationCanceledException("The run was cancelled.")),
        _ => throw new ArgumentOutOfRangeException(nameof(answer)),
    };

    private static Home Arrange(ReeveDbContext dbContext, bool supportsTypedCommands, Func<Task> answer)
    {
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var user = new User(Guid.NewGuid(), "member", "Household Member", "member@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, clock.UtcNow));

        var deviceId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, deviceId, "0x00124b0022aa55bb", "Test Device", "Lock", null,
            DeviceAvailability.Online, clock.UtcNow, pluginInstanceId: instanceId);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Lock,
            [new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, true, "Lock state", AllowedTokens: ["locked", "unlocked"])]);
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(device.ActiveSourceId!.Value, null, clock.UtcNow, clock.UtcNow,
            typedStateJson: null, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, "vendor.raw_mode", "Raw Mode", true, null));
        dbContext.SaveChanges();

        var plugin = Substitute.For<IInputPlugin>();
        plugin.SupportsTypedCommands.Returns(supportsTypedCommands);
        plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<DeviceCommand>(), Arg.Any<CancellationToken>()).Returns(_ => answer());
        plugin.SendDeviceCommandAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => answer());
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(instanceId).Returns(plugin);
        manager.GetPluginTypeId(instanceId).Returns("test.plugin");

        var authorization = new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), clock);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, Substitute.For<IDeviceRealtimeNotifier>(), TestDomainMetrics.Create(),
            Substitute.For<IAuditWriter>(), authorization, accessor, TestAccessContexts.Create(dbContext, authorization, accessor),
            Substitute.For<ICameraPtzQuietWindow>(), NullLogger<DeviceService>.Instance, TestSessionLoss.None(), new FakeLiveDeviceStates());
        return new Home(service, user.Id, deviceId);
    }

    private sealed record Home(DeviceService Service, Guid UserId, Guid DeviceId);
}
