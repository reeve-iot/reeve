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
using Reeve.Infrastructure.Authentication;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class DeviceServiceCanonicalCommandTests
{
    [Fact]
    public async Task SendCanonicalCommandAsync_refuses_retired_device_and_names_replacement()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_refuses_retired_device_and_names_replacement));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(dbContext, clock, deviceType: "Lock",
            descriptor: new CapabilityAvailabilityDescriptor(DeviceType.Lock,
                [new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, true, "Lock state", AllowedTokens: ["locked", "unlocked"])]),
            supportsTypedCommands: true);
        var retired = await dbContext.LogicalDevices.Include(device => device.Sources).SingleAsync(device => device.Id == deviceId);
        var result = LogicalDevice.RehomeSource(retired, retired.Sources.Single().Id, "Switch", null, Guid.NewGuid(), clock.UtcNow.AddSeconds(1));
        result.From.Rename("Retired lock", clock.UtcNow.AddSeconds(2));
        result.Target.Rename("Replacement switch", clock.UtcNow.AddSeconds(2));
        dbContext.LogicalDevices.Add(result.Target);
        await dbContext.SaveChangesAsync();

        var act = () => service.SendCanonicalCommandAsync(user.Id, deviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Lock, [DeviceCommandValue.Enum("lock.lockState", "locked")]));

        await act.Should().ThrowAsync<InvalidDeviceCommandException>().WithMessage("*Replacement switch*");
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_refuses_unauthorized_caller_before_naming_the_replacement()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_refuses_unauthorized_caller_before_naming_the_replacement));
        var (service, _, user, retiredId, replacement) = await ArrangeRetiredLockAsync(dbContext);
        dbContext.DeviceAccessOverrides.AddRange(
            new DeviceAccessOverride(user.Id, retiredId, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow),
            new DeviceAccessOverride(user.Id, replacement, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();

        var act = () => service.SendCanonicalCommandAsync(user.Id, retiredId, LockCommand());

        await act.Should().ThrowAsync<DeviceAccessDeniedException>();
    }

    [Fact]
    public async Task SetRawPropertiesAsync_refuses_unauthorized_caller_before_naming_the_replacement()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SetRawPropertiesAsync_refuses_unauthorized_caller_before_naming_the_replacement));
        var (service, _, user, retiredId, replacement) = await ArrangeRetiredLockAsync(dbContext);
        dbContext.DeviceAccessOverrides.AddRange(
            new DeviceAccessOverride(user.Id, retiredId, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow),
            new DeviceAccessOverride(user.Id, replacement, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();

        var act = () => service.SetRawPropertiesAsync(user.Id, retiredId,
            new Dictionary<string, JsonElement> { ["x"] = JsonSerializer.SerializeToElement(1) });

        await act.Should().ThrowAsync<DeviceAccessDeniedException>();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_does_not_name_a_replacement_the_caller_cannot_view()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_does_not_name_a_replacement_the_caller_cannot_view));
        var (service, _, user, retiredId, replacement) = await ArrangeRetiredLockAsync(dbContext);
        dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(user.Id, replacement, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();

        var act = () => service.SendCanonicalCommandAsync(user.Id, retiredId, LockCommand());

        var thrown = await act.Should().ThrowAsync<InvalidDeviceCommandException>();
        thrown.Which.Message.Should().Contain("retired").And.NotContain("Replacement switch");
    }

    [Fact]
    public async Task SendCanonicalCommandBypassingAccessAsync_refuses_a_retired_device_without_naming_the_replacement()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandBypassingAccessAsync_refuses_a_retired_device_without_naming_the_replacement));
        var (service, plugin, user, retiredId, _) = await ArrangeRetiredLockAsync(dbContext);

        var act = () => service.SendCanonicalCommandBypassingAccessAsync(user.Id, retiredId, LockCommand());

        var thrown = await act.Should().ThrowAsync<InvalidDeviceCommandException>();
        thrown.Which.Message.Should().Contain("retired").And.NotContain("Replacement switch");
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandBypassingAccessAsync_refusal_is_the_same_whether_or_not_a_replacement_exists()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandBypassingAccessAsync_refusal_is_the_same_whether_or_not_a_replacement_exists));
        var (service, _, user, retiredId, replacement) = await ArrangeRetiredLockAsync(dbContext);
        var withReplacement = await service.Invoking(item => item.SendCanonicalCommandBypassingAccessAsync(user.Id, retiredId, LockCommand()))
            .Should().ThrowAsync<InvalidDeviceCommandException>();
        await dbContext.LogicalDevices.Where(device => device.Id == replacement).ExecuteDeleteAsync();

        var withoutReplacement = await service.Invoking(item => item.SendCanonicalCommandBypassingAccessAsync(user.Id, retiredId, LockCommand()))
            .Should().ThrowAsync<InvalidDeviceCommandException>();

        withoutReplacement.Which.Message.Should().Be(withReplacement.Which.Message);
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_names_a_replacement_only_inside_the_tokens_device_scope()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_names_a_replacement_only_inside_the_tokens_device_scope));
        var (_, _, user, retiredId, _) = await ArrangeRetiredLockAsync(dbContext);
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var realAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity("test")));
        var scoped = Substitute.For<IAuthorizationService>();
        scoped.IsDeviceWithinPatScopeAsync(Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);
        scoped.FilterDevicesWithinPatScopeAsync(Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlySet<Guid>)new HashSet<Guid>());
        var service = new DeviceService(dbContext, clock, Substitute.For<IPluginInstanceManager>(), new FakeDeviceRealtimeNotifier(),
            TestDomainMetrics.Create(), Substitute.For<IAuditWriter>(), authorizationService: scoped, currentUserAccessor: accessor,
            accessContexts: TestAccessContexts.Create(dbContext, Substitute.For<IMemoryCache>(), realAuthz, accessor),
            ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None());

        var outside = await service.Invoking(item => item.SendCanonicalCommandAsync(user.Id, retiredId, LockCommand()))
            .Should().ThrowAsync<InvalidDeviceCommandException>();
        scoped.FilterDevicesWithinPatScopeAsync(Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlySet<Guid>)new HashSet<Guid>(call.Arg<IReadOnlyCollection<Guid>>()));
        var inside = await service.Invoking(item => item.SendCanonicalCommandAsync(user.Id, retiredId, LockCommand()))
            .Should().ThrowAsync<InvalidDeviceCommandException>();

        outside.Which.Message.Should().NotContain("Replacement switch");
        inside.Which.Message.Should().Contain("Replacement switch");
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_says_the_replacement_was_removed_when_it_is_gone()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_says_the_replacement_was_removed_when_it_is_gone));
        var (service, _, user, retiredId, replacement) = await ArrangeRetiredLockAsync(dbContext);
        await dbContext.LogicalDevices.Where(device => device.Id == replacement).ExecuteDeleteAsync();

        var act = () => service.SendCanonicalCommandAsync(user.Id, retiredId, LockCommand());

        await act.Should().ThrowAsync<InvalidDeviceCommandException>().WithMessage("*replacement was removed*");
    }

    private static CapabilityAvailabilityDescriptor LockOnlyDescriptor() => new(DeviceType.Lock,
        [new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, true, "Lock state", AllowedTokens: ["locked", "unlocked"])]);

    [Fact]
    public async Task The_sdk_facade_dispatches_a_command_and_answers_with_the_record_of_the_command_log()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(The_sdk_facade_dispatches_a_command_and_answers_with_the_record_of_the_command_log));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(dbContext, clock, deviceType: "Lock", descriptor: LockOnlyDescriptor(), supportsTypedCommands: true);
        Reeve.PluginAbstractions.Devices.IDeviceService sdk = service;

        var answer = await sdk.SendCanonicalCommandAsync(user.Id, deviceId, LockCommand());

        plugin.ReceivedCommands.Should().ContainSingle();
        var log = await dbContext.DeviceCommandLogs.SingleAsync(entity => entity.LogicalDeviceId == deviceId);
        answer.CommandLogId.Should().Be(log.Id);
        answer.DeviceId.Should().Be(deviceId);
        answer.CommandName.Should().Be("lock.lockState");
        answer.Status.Should().Be(CommandExecutionStatus.Accepted.ToString());
    }

    [Fact]
    public async Task The_sdk_facade_refuses_every_command_member_for_a_caller_who_may_not_control_the_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(The_sdk_facade_refuses_every_command_member_for_a_caller_who_may_not_control_the_device));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(dbContext, clock, deviceType: "Lock", descriptor: LockOnlyDescriptor(), supportsTypedCommands: true);
        Reeve.PluginAbstractions.Devices.IDeviceService sdk = service;
        var hiding = new DeviceAccessOverride(user.Id, deviceId, DeviceAccessOverrideMode.Hidden, clock.UtcNow);
        dbContext.DeviceAccessOverrides.Add(hiding);
        await dbContext.SaveChangesAsync();
        var values = new Dictionary<string, JsonElement> { ["lock.lockState"] = JsonSerializer.SerializeToElement("locked") };

        var canonical = () => sdk.SendCanonicalCommandAsync(user.Id, deviceId, LockCommand());
        var fromValues = () => sdk.SendCanonicalCommandFromValuesAsync(user.Id, deviceId, values);
        var raw = () => sdk.SetRawPropertiesAsync(user.Id, deviceId, new Dictionary<string, JsonElement> { ["x"] = JsonSerializer.SerializeToElement(1) });

        await canonical.Should().ThrowAsync<DeviceAccessDeniedException>();
        await fromValues.Should().ThrowAsync<DeviceAccessDeniedException>();
        await raw.Should().ThrowAsync<DeviceAccessDeniedException>();
        plugin.ReceivedCommands.Should().BeEmpty();

        dbContext.DeviceAccessOverrides.Remove(hiding);
        await dbContext.SaveChangesAsync();

        await canonical.Should().NotThrowAsync<DeviceAccessDeniedException>();
        await fromValues.Should().NotThrowAsync<DeviceAccessDeniedException>();
        await raw.Should().NotThrowAsync<DeviceAccessDeniedException>();
    }

    private static CanonicalDeviceCommandRequest LockCommand() =>
        new(DeviceType.Lock, [DeviceCommandValue.Enum("lock.lockState", "locked")]);

    private static async Task<(DeviceService Service, RecordingInputPlugin Plugin, User User, Guid RetiredId, Guid ReplacementId)> ArrangeRetiredLockAsync(
        ReeveDbContext dbContext)
    {
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(dbContext, clock, deviceType: "Lock",
            descriptor: new CapabilityAvailabilityDescriptor(DeviceType.Lock,
                [new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, true, "Lock state", AllowedTokens: ["locked", "unlocked"])]),
            supportsTypedCommands: true);
        var retired = await dbContext.LogicalDevices.Include(device => device.Sources).SingleAsync(device => device.Id == deviceId);
        var result = LogicalDevice.RehomeSource(retired, retired.Sources.Single().Id, "Switch", null, Guid.NewGuid(), clock.UtcNow.AddSeconds(1));
        result.Target.Rename("Replacement switch", clock.UtcNow.AddSeconds(2));
        dbContext.LogicalDevices.Add(result.Target);
        await dbContext.SaveChangesAsync();
        return (service, plugin, user, deviceId, result.Target.Id);
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_dispatches_typed_command_for_controllable_capability()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_dispatches_typed_command_for_controllable_capability));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, instanceId) = Arrange(
            dbContext,
            clock,
            deviceType: "Lock",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Lock,
                new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) }),
            supportsTypedCommands: true);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Lock,
            new[] { DeviceCommandValue.Enum("lock.lockState", "locked") });

        var response = await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        plugin.ReceivedCommands.Should().ContainSingle();
        var received = plugin.ReceivedCommands.Single();
        received.SourceId.Should().Be("0x00124b0022aa55bb");
        received.Command.DeviceType.Should().Be(DeviceType.Lock);
        received.Command.Values.Should().ContainSingle();
        received.Command.Values[0].Key.Should().Be("lock.lockState");
        received.Command.Values[0].Kind.Should().Be(CapabilityKind.Enum);
        received.Command.Values[0].TokenValue.Should().Be("locked");

        response.Status.Should().Be(CommandExecutionStatus.Accepted.ToString());
        dbContext.DeviceCommandLogs.Should().ContainSingle(entity =>
            entity.LogicalDeviceId == deviceId
            && entity.Status == CommandExecutionStatus.Accepted
            && entity.CommandName == "lock.lockState");
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_dispatches_in_range_number_command()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_dispatches_in_range_number_command));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Light",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Light,
                new[] { new CapabilityAvailability("light.brightness", CapabilityKind.Number, Controllable: true, "Brightness", Unit: "percent", Min: 0, Max: 100) }),
            supportsTypedCommands: true);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Light,
            new[] { DeviceCommandValue.Number("light.brightness", 50) });

        await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        plugin.ReceivedCommands.Should().ContainSingle();
        plugin.ReceivedCommands.Single().Command.Values[0].NumberValue.Should().Be(50);
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_enum_token_outside_catalog()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_enum_token_outside_catalog));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Climate",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Climate,
                new[] { new CapabilityAvailability("climate.mode", CapabilityKind.Enum, Controllable: true, "Mode", AllowedTokens: new[] { "heat", "cool", "auto" }) }),
            supportsTypedCommands: true);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Climate,
            new[] { DeviceCommandValue.Enum("climate.mode", "banana") });

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
        dbContext.DeviceCommandLogs.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_enum_token_outside_instance_descriptor()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_enum_token_outside_instance_descriptor));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Climate",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Climate,
                new[] { new CapabilityAvailability("climate.mode", CapabilityKind.Enum, Controllable: true, "Mode", AllowedTokens: new[] { "heat" }) }),
            supportsTypedCommands: true);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Climate,
            new[] { DeviceCommandValue.Enum("climate.mode", "cool") });

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
        dbContext.DeviceCommandLogs.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_a_token_outside_the_canonical_set()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_a_token_outside_the_canonical_set));
        var clock = new TestClock(new DateTimeOffset(2026, 8, 12, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Vacuum",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Vacuum,
                new[]
                {
                    new CapabilityAvailability(
                        "vacuum.command", CapabilityKind.Enum, Controllable: true, "Command",
                        AllowedTokens: VacuumCommandTokens.All),
                }),
            supportsTypedCommands: true);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Vacuum,
            new[] { DeviceCommandValue.Enum("vacuum.command", "returntobase") });

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_dispatches_enum_token_within_instance_descriptor()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_dispatches_enum_token_within_instance_descriptor));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Climate",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Climate,
                new[] { new CapabilityAvailability("climate.mode", CapabilityKind.Enum, Controllable: true, "Mode", AllowedTokens: new[] { "heat" }) }),
            supportsTypedCommands: true);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Climate,
            new[] { DeviceCommandValue.Enum("climate.mode", "heat") });

        await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        plugin.ReceivedCommands.Should().ContainSingle();
        plugin.ReceivedCommands.Single().Command.Values[0].TokenValue.Should().Be("heat");
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_delivers_a_chime_play_command_to_the_plugin()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_delivers_a_chime_play_command_to_the_plugin));
        var clock = new TestClock(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Chime",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Chime,
                new[]
                {
                    new CapabilityAvailability(
                        "chime.command", CapabilityKind.Enum, Controllable: true, "Command",
                        AllowedTokens: ChimeCommandTokens.All),
                }),
            supportsTypedCommands: true);

        await service.SendCanonicalCommandAsync(
            user.Id, deviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Chime, new[] { DeviceCommandValue.Enum("chime.command", ChimeCommandTokens.Play) }));

        var command = plugin.ReceivedCommands.Should().ContainSingle().Subject.Command;
        command.Values.Should().ContainSingle().Which.Should().Match<DeviceCommandValue>(
            v => v.Key == "chime.command" && v.TokenValue == "play");
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_delivers_an_appliance_pause_command_to_the_plugin()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_delivers_an_appliance_pause_command_to_the_plugin));
        var clock = new TestClock(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Appliance",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Appliance,
                new[]
                {
                    new CapabilityAvailability(
                        "appliance.command", CapabilityKind.Enum, Controllable: true, "Command",
                        AllowedTokens: ApplianceCommandTokens.All),
                }),
            supportsTypedCommands: true);

        await service.SendCanonicalCommandAsync(
            user.Id, deviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Appliance, new[] { DeviceCommandValue.Enum("appliance.command", ApplianceCommandTokens.Pause) }));

        var command = plugin.ReceivedCommands.Should().ContainSingle().Subject.Command;
        command.Values.Should().ContainSingle().Which.Should().Match<DeviceCommandValue>(
            v => v.Key == "appliance.command" && v.TokenValue == "pause");
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_delivers_an_air_purifier_filter_reset_to_the_plugin()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_delivers_an_air_purifier_filter_reset_to_the_plugin));
        var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "AirPurifier",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.AirPurifier,
                new[]
                {
                    new CapabilityAvailability(
                        "airpurifier.command", CapabilityKind.Enum, Controllable: true, "Command",
                        AllowedTokens: AirPurifierCommandTokens.All),
                }),
            supportsTypedCommands: true);

        await service.SendCanonicalCommandAsync(
            user.Id, deviceId,
            new CanonicalDeviceCommandRequest(DeviceType.AirPurifier, new[] { DeviceCommandValue.Enum("airpurifier.command", AirPurifierCommandTokens.ResetCarbonFilter) }));

        var command = plugin.ReceivedCommands.Should().ContainSingle().Subject.Command;
        command.Values.Should().ContainSingle().Which.Should().Match<DeviceCommandValue>(
            v => v.Key == "airpurifier.command" && v.TokenValue == "reset_carbon_filter");
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_number_above_catalog_max()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_number_above_catalog_max));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Light",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Light,
                new[] { new CapabilityAvailability("light.brightness", CapabilityKind.Number, Controllable: true, "Brightness", Unit: "percent", Min: 0, Max: 100) }),
            supportsTypedCommands: true);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Light,
            new[] { DeviceCommandValue.Number("light.brightness", 500) });

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public async Task SendCanonicalCommandAsync_rejects_non_finite_number(double value)
    {
        using var dbContext = TestDbContextFactory.Create($"{nameof(SendCanonicalCommandAsync_rejects_non_finite_number)}_{value}");
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Light",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Light,
                new[] { new CapabilityAvailability("light.brightness", CapabilityKind.Number, Controllable: true, "Brightness", Unit: "percent", Min: 0, Max: 100) }),
            supportsTypedCommands: true);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Light,
            new[] { DeviceCommandValue.Number("light.brightness", value) });

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        var ex = (await action.Should().ThrowAsync<InvalidDeviceCommandException>()).Which;
        ex.Message.Should().Contain("finite")
            .And.NotContain("learn.microsoft.com")
            .And.NotContain("valid JSON");
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_capability_marked_not_controllable()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_capability_marked_not_controllable));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Lock",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Lock,
                new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: false, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) }),
            supportsTypedCommands: true);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Lock,
            new[] { DeviceCommandValue.Enum("lock.lockState", "locked") });

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_capability_absent_from_descriptor()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_capability_absent_from_descriptor));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Light",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Light,
                new[] { new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Is on") }),
            supportsTypedCommands: true);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Light,
            new[] { DeviceCommandValue.Number("light.brightness", 50) });

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task SendCanonicalCommandAsync_dispatches_switch_channel_toggle(int channelIndex)
    {
        using var dbContext = TestDbContextFactory.Create($"{nameof(SendCanonicalCommandAsync_dispatches_switch_channel_toggle)}_{channelIndex}");
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Switch",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Switch,
                [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: true, "Channels")
                {
                    Channels = [new ChannelDeclaration(0, "left", "Left"), new ChannelDeclaration(1, "right", "Right")],
                }]),
            supportsTypedCommands: true,
            typedState: TwoGangSwitch());

        var key = $"switch.channels[{channelIndex}].isOn";
        var request = new CanonicalDeviceCommandRequest(DeviceType.Switch, new[] { DeviceCommandValue.Toggle(key, true) });

        await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        plugin.ReceivedCommands.Should().ContainSingle();
        var received = plugin.ReceivedCommands.Single().Command;
        received.DeviceType.Should().Be(DeviceType.Switch);
        received.Values.Should().ContainSingle();
        received.Values[0].Key.Should().Be(key);
        received.Values[0].Kind.Should().Be(CapabilityKind.Toggle);
        received.Values[0].BoolValue.Should().Be(true);
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_dispatches_outlet_channel_toggle()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_dispatches_outlet_channel_toggle));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Outlet",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Outlet,
                [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, Controllable: true, "Channels")
                {
                    Channels = [new ChannelDeclaration(0, "plug", "Outlet")],
                }]),
            supportsTypedCommands: true,
            typedState: SingleOutlet());

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Outlet,
            new[] { DeviceCommandValue.Toggle("outlet.channels[0].isOn", false) });

        await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        plugin.ReceivedCommands.Should().ContainSingle();
        var received = plugin.ReceivedCommands.Single().Command;
        received.Values[0].Key.Should().Be("outlet.channels[0].isOn");
        received.Values[0].BoolValue.Should().Be(false);
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_refuses_a_declared_read_only_channel()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_refuses_a_declared_read_only_channel));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Outlet",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Outlet,
                [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, Controllable: true, "Channels")
                {
                    Channels = [new ChannelDeclaration(0, "monitor", "Monitor", Controllable: false)],
                }]),
            supportsTypedCommands: true,
            typedState: SingleOutlet());
        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Outlet,
            [DeviceCommandValue.Toggle("outlet.channels[0].isOn", true)]);

        await FluentActions.Invoking(() => service.SendCanonicalCommandAsync(user.Id, deviceId, request))
            .Should().ThrowAsync<InvalidDeviceCommandException>();

        plugin.ReceivedCommands.Should().BeEmpty();
        dbContext.DeviceCommandLogs.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_isOff_channel_member()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_isOff_channel_member));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext, clock, deviceType: "Switch",
            descriptor: new CapabilityAvailabilityDescriptor(DeviceType.Switch,
                [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: true, "Channels")
                {
                    Channels = [new ChannelDeclaration(0, "left", "Left"), new ChannelDeclaration(1, "right", "Right")],
                }]),
            supportsTypedCommands: true, typedState: TwoGangSwitch());
        var request = new CanonicalDeviceCommandRequest(DeviceType.Switch,
            new[] { DeviceCommandValue.Toggle("switch.channels[0].isOff", true) });

        await FluentActions.Invoking(() => service.SendCanonicalCommandAsync(user.Id, deviceId, request))
            .Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_channel_index_out_of_range()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_channel_index_out_of_range));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Switch",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Switch,
                [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: true, "Channels")
                {
                    Channels = [new ChannelDeclaration(0, "left", "Left"), new ChannelDeclaration(1, "right", "Right")],
                }]),
            supportsTypedCommands: true,
            typedState: TwoGangSwitch());

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Switch,
            new[] { DeviceCommandValue.Toggle("switch.channels[2].isOn", true) });

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
        dbContext.DeviceCommandLogs.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_channel_value_that_is_not_a_toggle()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_channel_value_that_is_not_a_toggle));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Switch",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Switch,
                [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: true, "Channels")
                {
                    Channels = [new ChannelDeclaration(0, "left", "Left"), new ChannelDeclaration(1, "right", "Right")],
                }]),
            supportsTypedCommands: true,
            typedState: TwoGangSwitch());

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Switch,
            new[] { DeviceCommandValue.Number("switch.channels[0].isOn", 1) });

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_channel_toggle_when_channels_not_controllable()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_channel_toggle_when_channels_not_controllable));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Switch",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Switch,
                new[] { new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: false, "Channels") }),
            supportsTypedCommands: true,
            typedState: TwoGangSwitch());

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Switch,
            new[] { DeviceCommandValue.Toggle("switch.channels[0].isOn", true) });

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_number_above_descriptor_max_when_catalog_unbounded()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_number_above_descriptor_max_when_catalog_unbounded));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Climate",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Climate,
                new[] { new CapabilityAvailability("climate.targetTemperature", CapabilityKind.Number, Controllable: true, "Target temperature", Unit: "celsius", Min: 5, Max: 35) }),
            supportsTypedCommands: true);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Climate,
            new[] { DeviceCommandValue.Number("climate.targetTemperature", 999) });

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_number_below_descriptor_min_when_catalog_unbounded()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_number_below_descriptor_min_when_catalog_unbounded));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Climate",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Climate,
                new[] { new CapabilityAvailability("climate.targetTemperature", CapabilityKind.Number, Controllable: true, "Target temperature", Unit: "celsius", Min: 5, Max: 35) }),
            supportsTypedCommands: true);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Climate,
            new[] { DeviceCommandValue.Number("climate.targetTemperature", -499.5) });

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_dispatches_number_within_descriptor_range_when_catalog_unbounded()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_dispatches_number_within_descriptor_range_when_catalog_unbounded));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Climate",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Climate,
                new[] { new CapabilityAvailability("climate.targetTemperature", CapabilityKind.Number, Controllable: true, "Target temperature", Unit: "celsius", Min: 5, Max: 35) }),
            supportsTypedCommands: true);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Climate,
            new[] { DeviceCommandValue.Number("climate.targetTemperature", 21) });

        await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        plugin.ReceivedCommands.Should().ContainSingle();
        plugin.ReceivedCommands.Single().Command.Values[0].NumberValue.Should().Be(21);
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_text_value_with_control_character()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_text_value_with_control_character));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Light",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Light,
                new[] { new CapabilityAvailability("light.effect", CapabilityKind.Text, Controllable: true, "Effect") }),
            supportsTypedCommands: true);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Light,
            new[] { DeviceCommandValue.Text("light.effect", "rain" + (char)0 + "bow") });

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_more_than_max_values()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_more_than_max_values));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Light",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Light,
                new[] { new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Is on") }),
            supportsTypedCommands: true);

        var values = Enumerable.Range(0, 65)
            .Select(_ => DeviceCommandValue.Toggle("light.isOn", true))
            .ToArray();
        var request = new CanonicalDeviceCommandRequest(DeviceType.Light, values);

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_mismatched_request_device_type()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_mismatched_request_device_type));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Light",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Light,
                new[] { new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Is on") }),
            supportsTypedCommands: true);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Climate,
            new[] { DeviceCommandValue.Toggle("light.isOn", true) });

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await action.Should().ThrowAsync<InvalidDeviceCommandException>(
            because: "request.DeviceType must match the device entity's resolved type");
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_with_same_idempotency_key_across_replicas_actuates_once()
    {
        var dbName = nameof(SendCanonicalCommandAsync_with_same_idempotency_key_across_replicas_actuates_once);
        using var seedContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 6, 22, 12, 0, 0, TimeSpan.Zero));

        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Lock,
            new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) });
        var (user, deviceId, instanceId) = SeedDevice(seedContext, clock, "Lock", descriptor);

        using var replicaAContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        using var replicaBContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var (serviceA, pluginA) = BuildReplica(replicaAContext, clock, instanceId);
        var (serviceB, pluginB) = BuildReplica(replicaBContext, clock, instanceId);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Lock,
            new[] { DeviceCommandValue.Enum("lock.lockState", "locked") });
        const string idempotencyKey = "client-retry-001";

        var first = await serviceA.SendCanonicalCommandAsync(user.Id, deviceId, request, idempotencyKey: idempotencyKey);
        var second = await serviceB.SendCanonicalCommandAsync(user.Id, deviceId, request, idempotencyKey: idempotencyKey);

        pluginA.ReceivedCommands.Should().ContainSingle("replica A dispatched the original command");
        pluginB.ReceivedCommands.Should().BeEmpty("replica B must NOT re-dispatch a command already accepted under the same idempotency key");

        seedContext.DeviceCommandLogs.AsNoTracking()
            .Count(e => e.LogicalDeviceId == deviceId)
            .Should().Be(1, "a single logical command must yield a single command-log row across replicas");
        second.CommandLogId.Should().Be(first.CommandLogId, "the retry must return the first replica's command result");
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_with_different_idempotency_keys_across_replicas_actuates_twice()
    {
        var dbName = nameof(SendCanonicalCommandAsync_with_different_idempotency_keys_across_replicas_actuates_twice);
        using var seedContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 6, 22, 12, 0, 0, TimeSpan.Zero));

        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Lock,
            new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) });
        var (user, deviceId, instanceId) = SeedDevice(seedContext, clock, "Lock", descriptor);

        using var replicaAContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        using var replicaBContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var (serviceA, pluginA) = BuildReplica(replicaAContext, clock, instanceId);
        var (serviceB, pluginB) = BuildReplica(replicaBContext, clock, instanceId);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Lock,
            new[] { DeviceCommandValue.Enum("lock.lockState", "locked") });

        await serviceA.SendCanonicalCommandAsync(user.Id, deviceId, request, idempotencyKey: "key-A");
        await serviceB.SendCanonicalCommandAsync(user.Id, deviceId, request, idempotencyKey: "key-B");

        pluginA.ReceivedCommands.Should().ContainSingle();
        pluginB.ReceivedCommands.Should().ContainSingle("a distinct idempotency key is a distinct command and must be dispatched");
        seedContext.DeviceCommandLogs.AsNoTracking()
            .Count(e => e.LogicalDeviceId == deviceId)
            .Should().Be(2, "two distinct keys must produce two command-log rows");
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_without_idempotency_key_across_replicas_actuates_twice()
    {
        var dbName = nameof(SendCanonicalCommandAsync_without_idempotency_key_across_replicas_actuates_twice);
        using var seedContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 6, 22, 12, 0, 0, TimeSpan.Zero));

        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Lock,
            new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) });
        var (user, deviceId, instanceId) = SeedDevice(seedContext, clock, "Lock", descriptor);

        using var replicaAContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        using var replicaBContext = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var (serviceA, pluginA) = BuildReplica(replicaAContext, clock, instanceId);
        var (serviceB, pluginB) = BuildReplica(replicaBContext, clock, instanceId);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Lock,
            new[] { DeviceCommandValue.Enum("lock.lockState", "locked") });

        await serviceA.SendCanonicalCommandAsync(user.Id, deviceId, request, idempotencyKey: null);
        await serviceB.SendCanonicalCommandAsync(user.Id, deviceId, request, idempotencyKey: null);

        pluginA.ReceivedCommands.Should().ContainSingle();
        pluginB.ReceivedCommands.Should().ContainSingle();
        seedContext.DeviceCommandLogs.AsNoTracking()
            .Count(e => e.LogicalDeviceId == deviceId)
            .Should().Be(2, "keyless commands keep the prior per-request behaviour");
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_with_same_idempotency_key_across_two_devices_actuates_both()
    {
        var dbName = nameof(SendCanonicalCommandAsync_with_same_idempotency_key_across_two_devices_actuates_both);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 6, 22, 12, 0, 0, TimeSpan.Zero));

        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Lock,
            new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) });

        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var (deviceAId, instanceAId) = SeedDeviceForUser(dbContext, clock, user, "Lock", descriptor, "0x00124b0022aa0001");
        var (deviceBId, instanceBId) = SeedDeviceForUser(dbContext, clock, user, "Lock", descriptor, "0x00124b0022aa0002");

        var pluginA = new RecordingInputPlugin(supportsTypedCommands: true);
        var pluginB = new RecordingInputPlugin(supportsTypedCommands: true);
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(instanceAId).Returns(pluginA);
        manager.GetInputPlugin(instanceBId).Returns(pluginB);
        manager.GetPluginTypeId(instanceAId).Returns("test.plugin");
        manager.GetPluginTypeId(instanceBId).Returns("test.plugin");

        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(
            dbContext,
            clock,
            manager,
            new FakeDeviceRealtimeNotifier(),
            TestDomainMetrics.Create(),
            Substitute.For<IAuditWriter>(),
            authorizationService: deviceAuthz,
            currentUserAccessor: deviceAccessor,
            accessContexts: TestAccessContexts.Create(dbContext, Substitute.For<IMemoryCache>(), deviceAuthz, deviceAccessor),
            ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None());

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Lock,
            new[] { DeviceCommandValue.Enum("lock.lockState", "locked") });
        const string sharedKey = "good-night-scene-001";

        var responseA = await service.SendCanonicalCommandAsync(user.Id, deviceAId, request, idempotencyKey: sharedKey);
        var responseB = await service.SendCanonicalCommandAsync(user.Id, deviceBId, request, idempotencyKey: sharedKey);

        pluginA.ReceivedCommands.Should().ContainSingle("device A must be actuated");
        pluginB.ReceivedCommands.Should().ContainSingle("device B must be actuated despite sharing the idempotency key with device A");

        responseA.Status.Should().Be(CommandExecutionStatus.Accepted.ToString());
        responseB.Status.Should().Be(CommandExecutionStatus.Accepted.ToString());
        responseB.CommandLogId.Should().NotBe(responseA.CommandLogId, "each device gets its own command-log row");

        dbContext.DeviceCommandLogs.AsNoTracking().Count(e => e.LogicalDeviceId == deviceAId)
            .Should().Be(1, "device A has its own command-log row");
        dbContext.DeviceCommandLogs.AsNoTracking().Count(e => e.LogicalDeviceId == deviceBId)
            .Should().Be(1, "device B has its own command-log row keyed under the same client key");
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_with_same_idempotency_key_on_same_device_still_dedups()
    {
        var dbName = nameof(SendCanonicalCommandAsync_with_same_idempotency_key_on_same_device_still_dedups);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 6, 22, 12, 0, 0, TimeSpan.Zero));

        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Lock,
            new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) });
        var (user, deviceId, instanceId) = SeedDevice(dbContext, clock, "Lock", descriptor);
        var (service, plugin) = BuildReplica(dbContext, clock, instanceId);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Lock,
            new[] { DeviceCommandValue.Enum("lock.lockState", "locked") });
        const string sharedKey = "same-device-retry-001";

        var first = await service.SendCanonicalCommandAsync(user.Id, deviceId, request, idempotencyKey: sharedKey);
        var second = await service.SendCanonicalCommandAsync(user.Id, deviceId, request, idempotencyKey: sharedKey);

        plugin.ReceivedCommands.Should().ContainSingle("a same-device retry of the same key must not re-dispatch");
        dbContext.DeviceCommandLogs.AsNoTracking().Count(e => e.LogicalDeviceId == deviceId)
            .Should().Be(1, "same device + same key collapses to a single row");
        second.CommandLogId.Should().Be(first.CommandLogId, "the retry returns the first command's result");
    }

    [Fact]
    public async Task SendCanonicalCommandToSourceAsync_with_same_idempotency_key_across_two_sources_actuates_both()
    {
        var dbName = nameof(SendCanonicalCommandToSourceAsync_with_same_idempotency_key_across_two_sources_actuates_both);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 8, 16, 12, 0, 0, TimeSpan.Zero));

        var seeded = SeedTwoSourceLock(dbContext, clock);

        var pluginA = new RecordingInputPlugin(supportsTypedCommands: true);
        var pluginB = new RecordingInputPlugin(supportsTypedCommands: true);
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(seeded.InstanceAId).Returns(pluginA);
        manager.GetInputPlugin(seeded.InstanceBId).Returns(pluginB);
        manager.GetPluginTypeId(seeded.InstanceAId).Returns("test.plugin");
        manager.GetPluginTypeId(seeded.InstanceBId).Returns("test.plugin");

        var service = BuildService(dbContext, clock, manager);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Lock,
            new[] { DeviceCommandValue.Enum("lock.lockState", "locked") });
        const string sharedKey = "close-both-copies-001";

        var responseA = await service.SendCanonicalCommandToSourceAsync(
            seeded.User.Id, seeded.SourceAId, request, idempotencyKey: sharedKey);
        var responseB = await service.SendCanonicalCommandToSourceAsync(
            seeded.User.Id, seeded.SourceBId, request, idempotencyKey: sharedKey);

        pluginB.ReceivedCommands.Should().ContainSingle(
            "the second physical device must be actuated, not answered with the first one's response");
        pluginA.ReceivedCommands.Should().ContainSingle();

        responseB.CommandLogId.Should().NotBe(responseA.CommandLogId, "each physical device gets its own command-log row");
        dbContext.DeviceCommandLogs.AsNoTracking().Count(e => e.DeviceSourceId == seeded.SourceAId).Should().Be(1);
        dbContext.DeviceCommandLogs.AsNoTracking().Count(e => e.DeviceSourceId == seeded.SourceBId).Should().Be(1);
    }

    [Fact]
    public async Task SendCanonicalCommandToSourceAsync_with_same_idempotency_key_on_same_source_still_dedups()
    {
        var dbName = nameof(SendCanonicalCommandToSourceAsync_with_same_idempotency_key_on_same_source_still_dedups);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 8, 16, 12, 0, 0, TimeSpan.Zero));

        var seeded = SeedTwoSourceLock(dbContext, clock);

        var pluginA = new RecordingInputPlugin(supportsTypedCommands: true);
        var pluginB = new RecordingInputPlugin(supportsTypedCommands: true);
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(seeded.InstanceAId).Returns(pluginA);
        manager.GetInputPlugin(seeded.InstanceBId).Returns(pluginB);
        manager.GetPluginTypeId(seeded.InstanceAId).Returns("test.plugin");
        manager.GetPluginTypeId(seeded.InstanceBId).Returns("test.plugin");

        var service = BuildService(dbContext, clock, manager);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Lock,
            new[] { DeviceCommandValue.Enum("lock.lockState", "locked") });
        const string sharedKey = "same-source-retry-001";

        var first = await service.SendCanonicalCommandToSourceAsync(
            seeded.User.Id, seeded.SourceAId, request, idempotencyKey: sharedKey);
        var second = await service.SendCanonicalCommandToSourceAsync(
            seeded.User.Id, seeded.SourceAId, request, idempotencyKey: sharedKey);

        pluginA.ReceivedCommands.Should().ContainSingle("a retry of the same key against the same physical device must not re-dispatch");
        pluginB.ReceivedCommands.Should().BeEmpty();
        second.CommandLogId.Should().Be(first.CommandLogId, "the retry returns the first command's result");
        dbContext.DeviceCommandLogs.AsNoTracking().Count(e => e.DeviceSourceId == seeded.SourceAId).Should().Be(1);
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_derives_the_unchanged_logical_idempotency_id()
    {
        var dbName = nameof(SendCanonicalCommandAsync_derives_the_unchanged_logical_idempotency_id);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 8, 16, 12, 0, 0, TimeSpan.Zero));

        var deviceId = new Guid("11111111-1111-1111-1111-111111111111");
        var userId = new Guid("22222222-2222-2222-2222-222222222222");
        const string key = "logical-id-stability-001";

        var user = new User(userId, "member", "Household Member", "member@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(userId, SeedIds.HouseholdMemberRoleId, clock.UtcNow));
        dbContext.SaveChanges();

        var instanceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, deviceId, "0x00124b0022aa9901", "Front Door", "Lock", null,
            DeviceAvailability.Online, clock.UtcNow, pluginInstanceId: instanceId);
        var descriptorDoc = JsonSerializer.SerializeToDocument(LockDescriptor(), CapabilityDescriptorSerialization.Options);
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(
            device.Sources.First().Id, null, clock.UtcNow, clock.UtcNow, typedStateJson: null, capabilityDescriptorJson: descriptorDoc));
        dbContext.SaveChanges();

        var plugin = new RecordingInputPlugin(supportsTypedCommands: true);
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(instanceId).Returns(plugin);
        manager.GetPluginTypeId(instanceId).Returns("test.plugin");

        var service = BuildService(dbContext, clock, manager);

        var response = await service.SendCanonicalCommandAsync(
            userId,
            deviceId,
            new CanonicalDeviceCommandRequest(DeviceType.Lock, new[] { DeviceCommandValue.Enum("lock.lockState", "locked") }),
            idempotencyKey: key);

        response.CommandLogId.Should().Be(
            new Guid("4d568e58-e58a-5d06-8748-4035c5eb51a5"),
            "a logical command carries no target source, and the id it derives must be the one the pre-RV7 code derived");
    }

    [Fact]
    public async Task SetRawPropertiesOnSourceAsync_gates_on_the_commanded_sources_own_capabilities()
    {
        var dbName = nameof(SetRawPropertiesOnSourceAsync_gates_on_the_commanded_sources_own_capabilities);
        using var dbContext = TestDbContextFactory.Create(dbName);
        var clock = new TestClock(new DateTimeOffset(2026, 8, 16, 12, 0, 0, TimeSpan.Zero));

        var seeded = SeedDivergentCapabilityDevice(dbContext, clock);

        var pluginA = new RecordingRawInputPlugin();
        var pluginB = new RecordingRawInputPlugin();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(seeded.InstanceAId).Returns(pluginA);
        manager.GetInputPlugin(seeded.InstanceBId).Returns(pluginB);
        manager.GetPluginTypeId(seeded.InstanceAId).Returns("test.plugin");
        manager.GetPluginTypeId(seeded.InstanceBId).Returns("test.plugin");

        var service = BuildService(dbContext, clock, manager);

        var brightness = new Dictionary<string, JsonElement>
        {
            ["light.brightness"] = JsonSerializer.SerializeToElement(42)
        };

        var response = await service.SetRawPropertiesOnSourceAsync(seeded.User.Id, seeded.SourceBId, brightness);

        response.Status.Should().Be(CommandExecutionStatus.Accepted.ToString());
        pluginB.ReceivedRawCommands.Should().ContainSingle(c => c.CommandName == "light.brightness");

        var toSourceA = async () => await service.SetRawPropertiesOnSourceAsync(seeded.User.Id, seeded.SourceAId, brightness);
        (await toSourceA.Should().ThrowAsync<InvalidDeviceCommandException>())
            .WithMessage("*light.brightness*");
        pluginA.ReceivedRawCommands.Should().BeEmpty();

        var toLogicalDevice = async () => await service.SetRawPropertiesAsync(seeded.User.Id, seeded.DeviceId, brightness);
        (await toLogicalDevice.Should().ThrowAsync<InvalidDeviceCommandException>())
            .WithMessage("*light.brightness*");
    }

    private static (User User, Guid DeviceId, Guid SourceAId, Guid SourceBId, Guid InstanceAId, Guid InstanceBId) SeedDivergentCapabilityDevice(
        ReeveDbContext dbContext,
        TestClock clock)
    {
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var deviceId = Guid.NewGuid();
        var instanceAId = Guid.NewGuid();
        var instanceBId = Guid.NewGuid();
        dbContext.SeedPluginInstance(instanceAId);
        dbContext.SeedPluginInstance(instanceBId);

        var sourceA = new DeviceSource(instanceAId, "0x00124b0022bb0001", "Light", null, clock.UtcNow);
        var sourceB = new DeviceSource(instanceBId, "0x00124b0022bb0002", "Light", null, clock.UtcNow);
        var device = new LogicalDevice(deviceId, "Light", "Merged Light", null, sourceA, clock.UtcNow);
        device.AttachSource(sourceB, clock.UtcNow);
        device.RecordSourceHealth(sourceA.Id, SourceHealth.Online, clock.UtcNow);
        device.RecordSourceHealth(sourceB.Id, SourceHealth.Online, clock.UtcNow);

        device.RecordSourceCapabilities(
            sourceA.Id,
            new[] { new Reeve.Domain.Entities.DeviceCapabilityDto("light.isOn", "Power", true) },
            clock.UtcNow);
        device.RecordSourceCapabilities(
            sourceB.Id,
            new[]
            {
                new Reeve.Domain.Entities.DeviceCapabilityDto("light.isOn", "Power", true),
                new Reeve.Domain.Entities.DeviceCapabilityDto("light.brightness", "Brightness", true)
            },
            clock.UtcNow);

        dbContext.LogicalDevices.Add(device);

        dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, "light.isOn", "Power", true, null));

        dbContext.SaveChanges();
        return (user, deviceId, sourceA.Id, sourceB.Id, instanceAId, instanceBId);
    }

    private sealed class RecordingRawInputPlugin : IInputPlugin
    {
        public List<(string SourceId, string CommandName, string PayloadJson)> ReceivedRawCommands { get; } = [];

        public bool SupportsTypedCommands => false;

        public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The raw-property path must not route through the typed command overload.");

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
        {
            ReceivedRawCommands.Add((deviceSourceId, commandName, payloadJson));
            return Task.CompletedTask;
        }

        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static CapabilityAvailabilityDescriptor LockDescriptor() => new(
        DeviceType.Lock,
        new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) });

    private static (User User, Guid DeviceId, Guid SourceAId, Guid SourceBId, Guid InstanceAId, Guid InstanceBId) SeedTwoSourceLock(
        ReeveDbContext dbContext,
        TestClock clock)
    {
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var deviceId = Guid.NewGuid();
        var instanceAId = Guid.NewGuid();
        var instanceBId = Guid.NewGuid();
        dbContext.SeedPluginInstance(instanceAId);
        dbContext.SeedPluginInstance(instanceBId);

        var sourceA = new DeviceSource(instanceAId, "0x00124b0022aa0001", "Lock", null, clock.UtcNow);
        var sourceB = new DeviceSource(instanceBId, "0x00124b0022aa0002", "Lock", null, clock.UtcNow);
        var device = new LogicalDevice(deviceId, "Lock", "Merged Lock", null, sourceA, clock.UtcNow);
        device.AttachSource(sourceB, clock.UtcNow);
        device.RecordSourceHealth(sourceA.Id, SourceHealth.Online, clock.UtcNow);
        device.RecordSourceHealth(sourceB.Id, SourceHealth.Online, clock.UtcNow);
        dbContext.LogicalDevices.Add(device);

        foreach (var sourceId in new[] { sourceA.Id, sourceB.Id })
        {
            var descriptorDoc = JsonSerializer.SerializeToDocument(LockDescriptor(), CapabilityDescriptorSerialization.Options);
            dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(
                sourceId, null, clock.UtcNow, clock.UtcNow, typedStateJson: null, capabilityDescriptorJson: descriptorDoc));
        }

        dbContext.SaveChanges();
        return (user, deviceId, sourceA.Id, sourceB.Id, instanceAId, instanceBId);
    }

    private static DeviceService BuildService(ReeveDbContext dbContext, TestClock clock, IPluginInstanceManager manager)
    {
        var authorizationService = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var accessor = Substitute.For<ICurrentUserAccessor>();
        return new(
            dbContext, clock, manager, new FakeDeviceRealtimeNotifier(),
            TestDomainMetrics.Create(), Substitute.For<IAuditWriter>(),
            authorizationService: authorizationService, currentUserAccessor: accessor,
            accessContexts: TestAccessContexts.Create(dbContext, Substitute.For<IMemoryCache>(), authorizationService, accessor),
            ptzQuietWindow: Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceService>.Instance,
            sessionLoss: TestSessionLoss.None());
    }

    private static (User User, Guid DeviceId, Guid InstanceId) SeedDevice(
        ReeveDbContext dbContext,
        TestClock clock,
        string deviceType,
        CapabilityAvailabilityDescriptor descriptor)
    {
        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var (deviceId, instanceId) = SeedDeviceForUser(dbContext, clock, user, deviceType, descriptor, "0x00124b0022aa55bb");
        return (user, deviceId, instanceId);
    }

    private static (Guid DeviceId, Guid InstanceId) SeedDeviceForUser(
        ReeveDbContext dbContext,
        TestClock clock,
        User user,
        string deviceType,
        CapabilityAvailabilityDescriptor descriptor,
        string externalId)
    {
        _ = user;
        var deviceId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext, deviceId, externalId, "Test Device", deviceType, null,
            DeviceAvailability.Online, clock.UtcNow, pluginInstanceId: instanceId);

        var activeSourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
        var descriptorDoc = JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(activeSourceId, null, clock.UtcNow, clock.UtcNow, typedStateJson: null, capabilityDescriptorJson: descriptorDoc));
        dbContext.SaveChanges();
        return (deviceId, instanceId);
    }

    private static (DeviceService Service, RecordingInputPlugin Plugin) BuildReplica(
        ReeveDbContext dbContext,
        TestClock clock,
        Guid instanceId)
    {
        var plugin = new RecordingInputPlugin(supportsTypedCommands: true);
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetInputPlugin(instanceId).Returns(plugin);
        manager.GetPluginTypeId(instanceId).Returns("test.plugin");

        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(
            dbContext,
            clock,
            manager,
            new FakeDeviceRealtimeNotifier(),
            TestDomainMetrics.Create(),
            Substitute.For<IAuditWriter>(),
            authorizationService: deviceAuthz,
            currentUserAccessor: deviceAccessor,
            accessContexts: TestAccessContexts.Create(dbContext, Substitute.For<IMemoryCache>(), deviceAuthz, deviceAccessor),
            ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None());
        return (service, plugin);
    }

    private static Reeve.Contracts.Devices.Canonical.SwitchDevice TwoGangSwitch() => new(
        Guid.NewGuid(), "0x00124b0022aa55bb", "Test Device", Online: true, LastUpdateUtc: DateTimeOffset.UnixEpoch,
        Channels: new[]
        {
            new Reeve.Contracts.Devices.Canonical.SwitchChannel(0, IsOn: false, Label: "Left"),
            new Reeve.Contracts.Devices.Canonical.SwitchChannel(1, IsOn: false, Label: "Right"),
        });

    private static Reeve.Contracts.Devices.Canonical.OutletDevice SingleOutlet() => new(
        Guid.NewGuid(), "0x00124b0022aa55bb", "Test Device", Online: true, LastUpdateUtc: DateTimeOffset.UnixEpoch,
        Channels: new[] { new Reeve.Contracts.Devices.Canonical.OutletChannel(0, IsOn: true, Label: "Outlet") });

    [Fact]
    public async Task SendCanonicalCommandAsync_throws_typed_not_supported_when_plugin_opts_out()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_throws_typed_not_supported_when_plugin_opts_out));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Lock",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Lock,
                new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) }),
            supportsTypedCommands: false);

        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Lock,
            new[] { DeviceCommandValue.Enum("lock.lockState", "locked") });

        var action = async () => await service.SendCanonicalCommandAsync(user.Id, deviceId, request);

        await action.Should().ThrowAsync<TypedCommandsNotSupportedException>();
        plugin.ReceivedCommands.Should().BeEmpty();
        dbContext.DeviceCommandLogs.Should().ContainSingle(entity => entity.Status == CommandExecutionStatus.Failed);
    }

    private static Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor ClimateDescriptor() => new(
        DeviceType.Climate,
        new[]
        {
            new CapabilityAvailability("climate.targetTemperature", CapabilityKind.Number, Controllable: true, "Target temperature", Unit: "celsius", Min: 5, Max: 35),
            new CapabilityAvailability("climate.mode", CapabilityKind.Enum, Controllable: true, "Mode", AllowedTokens: new[] { "system_off", "heat", "cool", "auto" }),
        });

    [Fact]
    public async Task SendCanonicalCommandFromValuesAsync_infers_number_kind_and_dispatches_typed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandFromValuesAsync_infers_number_kind_and_dispatches_typed));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext, clock, deviceType: "Climate", descriptor: ClimateDescriptor(), supportsTypedCommands: true);

        var values = new Dictionary<string, JsonElement>
        {
            ["climate.targetTemperature"] = JsonSerializer.SerializeToElement(21.5),
        };

        var response = await service.SendCanonicalCommandFromValuesAsync(user.Id, deviceId, values);

        plugin.ReceivedCommands.Should().ContainSingle("the widget path must dispatch through the typed overload, not the string one");
        var received = plugin.ReceivedCommands.Single().Command;
        received.DeviceType.Should().Be(DeviceType.Climate);
        received.Values.Should().ContainSingle();
        received.Values[0].Key.Should().Be("climate.targetTemperature");
        received.Values[0].Kind.Should().Be(CapabilityKind.Number);
        received.Values[0].NumberValue.Should().Be(21.5);
        response.Status.Should().Be(CommandExecutionStatus.Accepted.ToString());
    }

    [Fact]
    public async Task SendCanonicalCommandFromValuesAsync_infers_enum_kind_and_dispatches_typed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandFromValuesAsync_infers_enum_kind_and_dispatches_typed));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext, clock, deviceType: "Climate", descriptor: ClimateDescriptor(), supportsTypedCommands: true);

        var values = new Dictionary<string, JsonElement>
        {
            ["climate.mode"] = JsonSerializer.SerializeToElement("auto"),
        };

        await service.SendCanonicalCommandFromValuesAsync(user.Id, deviceId, values);

        plugin.ReceivedCommands.Should().ContainSingle();
        var received = plugin.ReceivedCommands.Single().Command;
        received.Values[0].Key.Should().Be("climate.mode");
        received.Values[0].Kind.Should().Be(CapabilityKind.Enum);
        received.Values[0].TokenValue.Should().Be("auto");
    }

    [Fact]
    public async Task SendCanonicalCommandFromValuesAsync_rejects_non_canonical_key_and_never_dispatches()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandFromValuesAsync_rejects_non_canonical_key_and_never_dispatches));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext, clock, deviceType: "Climate", descriptor: ClimateDescriptor(), supportsTypedCommands: true);

        var values = new Dictionary<string, JsonElement>
        {
            ["cluster/513/attribute/0"] = JsonSerializer.SerializeToElement(21),
        };

        var action = async () => await service.SendCanonicalCommandFromValuesAsync(user.Id, deviceId, values);

        await action.Should().ThrowAsync<InvalidDeviceCommandException>();
        plugin.ReceivedCommands.Should().BeEmpty();
        dbContext.DeviceCommandLogs.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCanonicalCommandAsync_rejects_labelled_channel_when_whole_list_is_read_only()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SendCanonicalCommandAsync_rejects_labelled_channel_when_whole_list_is_read_only));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var (service, plugin, user, deviceId, _) = Arrange(
            dbContext,
            clock,
            deviceType: "Switch",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Switch,
                [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, Controllable: false, "Channels",
                    ChannelLabels: [new ChannelLabel(0, "Read-only")])]),
            supportsTypedCommands: true,
            typedState: TwoGangSwitch());
        var request = new CanonicalDeviceCommandRequest(
            DeviceType.Switch,
            [DeviceCommandValue.Toggle("switch.channels[0].isOn", true)]);

        await FluentActions.Invoking(() => service.SendCanonicalCommandAsync(user.Id, deviceId, request))
            .Should().ThrowAsync<InvalidDeviceCommandException>();

        plugin.ReceivedCommands.Should().BeEmpty();
        dbContext.DeviceCommandLogs.Should().BeEmpty();
    }

    private static (DeviceService Service, RecordingInputPlugin Plugin, User User, Guid DeviceId, Guid InstanceId) Arrange(
        ReeveDbContext dbContext,
        TestClock clock,
        string deviceType,
        CapabilityAvailabilityDescriptor descriptor,
        bool supportsTypedCommands,
        CanonicalDevice? typedState = null)
    {
        var notifier = new FakeDeviceRealtimeNotifier();
        var cache = Substitute.For<IMemoryCache>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var manager = Substitute.For<IPluginInstanceManager>();
        var plugin = new RecordingInputPlugin(supportsTypedCommands);

        var user = CreateHouseholdMember(dbContext, clock.UtcNow);
        var deviceId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            "0x00124b0022aa55bb",
            "Test Device",
            deviceType,
            null,
            DeviceAvailability.Online,
            clock.UtcNow,
            pluginInstanceId: instanceId);

        var activeSourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
        var descriptorDoc = JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);
        var typedStateDoc = typedState is null
            ? null
            : JsonSerializer.SerializeToDocument(typedState, typedState.GetType(), TypedStateSerializerOptions);
        dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(activeSourceId, null, clock.UtcNow, clock.UtcNow, typedStateJson: typedStateDoc, capabilityDescriptorJson: descriptorDoc));
        dbContext.SaveChanges();

        manager.GetInputPlugin(instanceId).Returns(plugin);
        manager.GetPluginTypeId(instanceId).Returns("test.plugin");

        var deviceAuthz = new AuthorizationService(dbContext, HomeConfigs.Over(dbContext), clock);
        var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
        var service = new DeviceService(dbContext, clock, manager, notifier, TestDomainMetrics.Create(), auditWriter, authorizationService: deviceAuthz, currentUserAccessor: deviceAccessor, accessContexts: TestAccessContexts.Create(dbContext, cache, deviceAuthz, deviceAccessor), ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None());
        return (service, plugin, user, deviceId, instanceId);
    }

    private static readonly System.Text.Json.JsonSerializerOptions TypedStateSerializerOptions =
        new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private static User CreateHouseholdMember(ReeveDbContext dbContext, DateTimeOffset assignedAtUtc)
    {
        var user = new User(Guid.NewGuid(), "member", "Household Member", "member@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, assignedAtUtc));
        dbContext.SaveChanges();
        return user;
    }

    private sealed class FakeDeviceRealtimeNotifier : IDeviceRealtimeNotifier
    {
        public Task NotifyDeviceStateChangedAsync(DeviceStateChangedEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task NotifyDeviceAvailabilityChangedAsync(DeviceAvailabilityChangedEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task NotifyDeviceCommandStatusChangedAsync(DeviceCommandStatusChangedEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task NotifyDeviceEventOccurredAsync(Reeve.Contracts.DeviceEventOccurredEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RecordingInputPlugin(bool supportsTypedCommands) : IInputPlugin
    {
        public List<(string SourceId, DeviceCommand Command)> ReceivedCommands { get; } = [];

        public bool SupportsTypedCommands => supportsTypedCommands;

        public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
        {
            ReceivedCommands.Add((deviceSourceId, command));
            return Task.CompletedTask;
        }

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The canonical command path must not route through the raw command overload.");

        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
