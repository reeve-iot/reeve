using System.Text.Json;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Scenes;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;
using Reeve.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class SceneActivationCanonicalCommandTests
{
    [Fact]
    public async Task ActivateScene_dispatches_canonical_command_carrying_key_and_value_to_plugin()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_dispatches_canonical_command_carrying_key_and_value_to_plugin));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock);
        var user = harness.CreateHouseholdMember();

        var deviceId = harness.AddDevice(
            externalId: "0x00124b0099887766",
            deviceType: "Lock",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Lock,
                new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) }),
            out var plugin);

        var scene = new Scene(Guid.NewGuid(), "Lock Up", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions: true);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "lock.lockState", """{"kind":1,"tokenValue":"locked"}""", clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id);

        plugin.ReceivedCommands.Should().ContainSingle();
        var received = plugin.ReceivedCommands.Single();
        received.SourceId.Should().Be("0x00124b0099887766");
        received.Command.DeviceType.Should().Be(DeviceType.Lock);
        received.Command.Values.Should().ContainSingle();
        received.Command.Values[0].Key.Should().Be("lock.lockState");
        received.Command.Values[0].Kind.Should().Be(CapabilityKind.Enum);
        received.Command.Values[0].TokenValue.Should().Be("locked");
    }

    [Fact]
    public async Task ActivateScene_dispatches_multi_capability_command_for_one_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_dispatches_multi_capability_command_for_one_device));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock);
        var user = harness.CreateHouseholdMember();

        var deviceId = harness.AddDevice(
            externalId: "0x00124b00aabbccdd",
            deviceType: "Light",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Light,
                new[]
                {
                    new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Is on"),
                    new CapabilityAvailability("light.brightness", CapabilityKind.Number, Controllable: true, "Brightness", Unit: "percent", Min: 0, Max: 100),
                }),
            out var plugin);

        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions: true);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "light.isOn", """{"kind":0,"boolValue":true}""", clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "light.brightness", """{"kind":2,"numberValue":40}""", clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id);

        plugin.ReceivedCommands.Should().ContainSingle();
        var command = plugin.ReceivedCommands.Single().Command;
        command.Values.Should().HaveCount(2);
        command.Values.Should().Contain(v => v.Key == "light.isOn" && v.Kind == CapabilityKind.Toggle && v.BoolValue == true);
        command.Values.Should().Contain(v => v.Key == "light.brightness" && v.Kind == CapabilityKind.Number && v.NumberValue == 40);
    }

    [Fact]
    public async Task ActivateScene_one_device_failure_does_not_abort_the_others()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_one_device_failure_does_not_abort_the_others));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock);
        var user = harness.CreateHouseholdMember();

        var goodDeviceId = harness.AddDevice(
            externalId: "0xGOOD",
            deviceType: "Lock",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Lock,
                new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) }),
            out var goodPlugin);

        var badDeviceId = harness.AddDevice(
            externalId: "0xBAD",
            deviceType: "Lock",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Lock,
                new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) }),
            out var badPlugin);

        var scene = new Scene(Guid.NewGuid(), "Secure Home", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions: true);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, badDeviceId, "lock.lockState", """{"kind":1,"tokenValue":"banana"}""", clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, goodDeviceId, "lock.lockState", """{"kind":1,"tokenValue":"locked"}""", clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id);

        goodPlugin.ReceivedCommands.Should().ContainSingle();
        goodPlugin.ReceivedCommands.Single().Command.Values[0].TokenValue.Should().Be("locked");
        badPlugin.ReceivedCommands.Should().BeEmpty();
        dbContext.Scenes.Single(s => s.Id == scene.Id).LastActivatedAtUtc.Should().NotBeNull();
        harness.Logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains(badDeviceId.ToString()));
    }

    [Fact]
    public async Task ActivateScene_skips_a_device_whose_command_times_out_and_still_commands_the_others()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_skips_a_device_whose_command_times_out_and_still_commands_the_others));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock);
        var user = harness.CreateHouseholdMember();

        var slowDeviceId = harness.AddDevice(
            externalId: "0xSLOW",
            deviceType: "Light",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Light,
                new[]
                {
                    new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Is on"),
                    new CapabilityAvailability("light.brightness", CapabilityKind.Number, Controllable: true, "Brightness", Unit: "percent", Min: 0, Max: 100),
                }),
            out var slowPlugin);
        slowPlugin.ThrowOnSend = new TimeoutException("The adapter did not answer.");

        var goodDeviceId = harness.AddDevice(
            externalId: "0xGOOD",
            deviceType: "Lock",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Lock,
                new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) }),
            out var goodPlugin);

        var scene = new Scene(Guid.NewGuid(), "Goodnight", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions: true);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, slowDeviceId, "light.isOn", """{"kind":0,"boolValue":false}""", clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, slowDeviceId, "light.brightness", """{"kind":2,"numberValue":0}""", clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, goodDeviceId, "lock.lockState", """{"kind":1,"tokenValue":"locked"}""", clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var result = await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id);

        goodPlugin.ReceivedCommands.Should().ContainSingle();
        goodPlugin.ReceivedCommands.Single().Command.Values[0].TokenValue.Should().Be("locked");
        result.DispatchedActionCount.Should().Be(1);
        result.SkippedActions.Should().HaveCount(2)
            .And.OnlyContain(s => s.DeviceId == slowDeviceId && s.Reason == SkippedSceneActionReason.DeviceTimeout);
        result.SkippedActions.Select(s => s.CapabilityKey).Should().BeEquivalentTo("light.isOn", "light.brightness");
        harness.Logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains(slowDeviceId.ToString()));
        await dbContext.FlushCommandLogAsync();
        dbContext.DeviceCommandLogs.Should().Contain(e => e.LogicalDeviceId == slowDeviceId && e.Status == CommandExecutionStatus.TimedOut);
        dbContext.DeviceCommandLogs.Should().NotContain(e => e.LogicalDeviceId == slowDeviceId && e.Status == CommandExecutionStatus.Accepted);
    }

    [Fact]
    public async Task ActivateScene_skips_a_device_whose_plugin_did_not_deliver_the_command()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_skips_a_device_whose_plugin_did_not_deliver_the_command));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock);
        var user = harness.CreateHouseholdMember();
        var lockDescriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Lock,
            new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) });

        var lostDeviceId = harness.AddDevice(externalId: "0xLOST", deviceType: "Lock", descriptor: lockDescriptor, out var lostPlugin);
        lostPlugin.ThrowOnSend = new InvalidOperationException("The command was not delivered (outcome=NoSession).");
        var goodDeviceId = harness.AddDevice(externalId: "0xGOOD", deviceType: "Lock", descriptor: lockDescriptor, out var goodPlugin);

        var scene = new Scene(Guid.NewGuid(), "Lock up", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions: true);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, lostDeviceId, "lock.lockState", """{"kind":1,"tokenValue":"locked"}""", clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, goodDeviceId, "lock.lockState", """{"kind":1,"tokenValue":"locked"}""", clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var result = await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id);

        goodPlugin.ReceivedCommands.Should().ContainSingle();
        result.DispatchedActionCount.Should().Be(1);
        var skip = result.SkippedActions.Should().ContainSingle().Subject;
        skip.DeviceId.Should().Be(lostDeviceId);
        skip.Reason.Should().Be(SkippedSceneActionReason.CommandFailed);
        skip.Detail.Should().Contain("outcome=NoSession");
    }

    [Fact]
    public async Task ActivateScene_continues_when_one_device_plugin_has_not_migrated_to_typed_commands()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_continues_when_one_device_plugin_has_not_migrated_to_typed_commands));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock);
        var user = harness.CreateHouseholdMember();

        var migratedDeviceId = harness.AddDevice(
            externalId: "0xMIGRATED",
            deviceType: "Lock",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Lock,
                new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) }),
            out var migratedPlugin);

        var rawDeviceId = harness.AddDevice(
            externalId: "0xRAW",
            deviceType: "Lock",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Lock,
                new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) }),
            out var rawPlugin,
            supportsTypedCommands: false);

        var scene = new Scene(Guid.NewGuid(), "Lock Everything", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions: true);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, rawDeviceId, "lock.lockState", """{"kind":1,"tokenValue":"locked"}""", clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, migratedDeviceId, "lock.lockState", """{"kind":1,"tokenValue":"locked"}""", clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id);

        migratedPlugin.ReceivedCommands.Should().ContainSingle();
        rawPlugin.ReceivedCommands.Should().BeEmpty();
        await dbContext.FlushCommandLogAsync();
        dbContext.DeviceCommandLogs.Should().Contain(e => e.LogicalDeviceId == rawDeviceId && e.Status == CommandExecutionStatus.Failed);
    }

    [Fact]
    public async Task ActivateScene_with_bypass_on_actuates_a_device_the_user_cannot_control()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_with_bypass_on_actuates_a_device_the_user_cannot_control));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock);
        var user = harness.CreateUserWithoutDeviceControl();

        var deviceId = harness.AddDevice(
            externalId: "0x00124b00deadbeef",
            deviceType: "Lock",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Lock,
                new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) }),
            out var plugin);

        var scene = new Scene(Guid.NewGuid(), "Lock Up", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions: true);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "lock.lockState", """{"kind":1,"tokenValue":"locked"}""", clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var result = await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id);

        result.DispatchedActionCount.Should().Be(1);
        result.SkippedActions.Should().BeEmpty();
        plugin.ReceivedCommands.Should().ContainSingle(
            because: "a scene with BypassExecutorPermissions actuates its devices regardless of the activator's device access");
        plugin.ReceivedCommands.Single().Command.Values[0].TokenValue.Should().Be("locked");
    }

    [Fact]
    public async Task ActivateScene_with_bypass_off_skips_a_device_the_user_cannot_control()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_with_bypass_off_skips_a_device_the_user_cannot_control));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock);
        var user = harness.CreateUserWithoutDeviceControl();

        var deviceId = harness.AddDevice(
            externalId: "0x00124b00cafebabe",
            deviceType: "Lock",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Lock,
                new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) }),
            out var plugin);

        var scene = new Scene(Guid.NewGuid(), "Lock Up", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions: false);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "lock.lockState", """{"kind":1,"tokenValue":"locked"}""", clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var result = await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id);

        result.DispatchedActionCount.Should().Be(0);
        result.SkippedActions.Should().ContainSingle(s => s.Reason == SkippedSceneActionReason.DeviceAccessDenied);
        plugin.ReceivedCommands.Should().BeEmpty(
            because: "without bypass, a user who cannot control the device has the action skipped");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ActivateScene_skips_a_removed_device_as_not_found_and_still_commands_the_others(bool bypassExecutorPermissions)
    {
        using var dbContext = TestDbContextFactory.Create($"{nameof(ActivateScene_skips_a_removed_device_as_not_found_and_still_commands_the_others)}_{bypassExecutorPermissions}");
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock);
        var user = harness.CreateHouseholdMember();
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Light, new[] { new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Is on") });
        var keptId = harness.AddDevice("0x00124b00000a0001", "Light", descriptor, out var keptPlugin);
        var removedId = harness.AddDevice("0x00124b00000a0002", "Light", descriptor, out var removedPlugin);

        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions: bypassExecutorPermissions);
        AddToggle(scene, keptId, "light.isOn", clock);
        AddToggle(scene, removedId, "light.isOn", clock);
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();
        await dbContext.LogicalDevices.Where(device => device.Id == removedId).ExecuteDeleteAsync();
        dbContext.ChangeTracker.Clear();

        var result = await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id);

        result.DispatchedActionCount.Should().Be(1);
        result.SkippedActions.Should().ContainSingle(skip => skip.DeviceId == removedId && skip.Reason == SkippedSceneActionReason.DeviceNotFound);
        keptPlugin.ReceivedCommands.Should().ContainSingle();
        removedPlugin.ReceivedCommands.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ActivateScene_skips_only_the_action_whose_channel_is_gone(bool bypassExecutorPermissions)
    {
        using var dbContext = TestDbContextFactory.Create($"{nameof(ActivateScene_skips_only_the_action_whose_channel_is_gone)}_{bypassExecutorPermissions}");
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock);
        var user = harness.CreateHouseholdMember();

        var deviceId = harness.AddDevice(
            externalId: "0xSTRIP",
            deviceType: "Outlet",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Outlet,
                [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, Controllable: true, "Channels")
                {
                    Channels = [new ChannelDeclaration(0, "a", "One"), new ChannelDeclaration(1, "b", "Two")],
                }]),
            out var plugin);

        var scene = new Scene(Guid.NewGuid(), "Strip", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions);
        AddToggle(scene, deviceId, "outlet.channels[0].isOn", clock);
        AddToggle(scene, deviceId, "outlet.channels[2].isOn", clock);
        AddToggle(scene, deviceId, "outlet.channels[1].isOn", clock);
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var result = await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id);

        result.DispatchedActionCount.Should().Be(2);
        plugin.ReceivedCommands.Should().ContainSingle();
        plugin.ReceivedCommands.Single().Command.Values.Select(v => v.Key)
            .Should().Equal("outlet.channels[0].isOn", "outlet.channels[1].isOn");
        var skipped = result.SkippedActions.Should().ContainSingle().Subject;
        skipped.CapabilityKey.Should().Be("outlet.channels[2].isOn");
        skipped.Code.Should().Be(DeviceModelFindingCodes.ChannelMissing);
        skipped.Reason.Should().Be(SkippedSceneActionReason.ValidationRejected);
    }

    [Fact]
    public async Task ActivateScene_skips_only_the_action_on_a_read_only_channel()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_skips_only_the_action_on_a_read_only_channel));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock);
        var user = harness.CreateHouseholdMember();

        var deviceId = harness.AddDevice(
            externalId: "0xSTRIPRO",
            deviceType: "Outlet",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Outlet,
                [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, Controllable: true, "Channels")
                {
                    Channels = [new ChannelDeclaration(0, "a", "One"), new ChannelDeclaration(1, "b", "Two", Controllable: false)],
                }]),
            out var plugin);

        var scene = new Scene(Guid.NewGuid(), "Strip", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions: true);
        AddToggle(scene, deviceId, "outlet.channels[1].isOn", clock);
        AddToggle(scene, deviceId, "outlet.channels[0].isOn", clock);
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var result = await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id);

        result.DispatchedActionCount.Should().Be(1);
        plugin.ReceivedCommands.Single().Command.Values.Select(v => v.Key).Should().Equal("outlet.channels[0].isOn");
        var skipped = result.SkippedActions.Should().ContainSingle().Subject;
        skipped.CapabilityKey.Should().Be("outlet.channels[1].isOn");
        skipped.Code.Should().Be(DeviceModelFindingCodes.CapabilityControllabilityLost);
    }

    [Fact]
    public async Task ActivateScene_skips_only_the_action_whose_value_is_outside_the_domain()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_skips_only_the_action_whose_value_is_outside_the_domain));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock);
        var user = harness.CreateHouseholdMember();

        var deviceId = harness.AddDevice(
            externalId: "0xDIM",
            deviceType: "Light",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Light,
                new[]
                {
                    new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Is on"),
                    new CapabilityAvailability("light.brightness", CapabilityKind.Number, Controllable: true, "Brightness", Unit: "percent", Min: 0, Max: 100),
                }),
            out var plugin);

        var scene = new Scene(Guid.NewGuid(), "Dim", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions: true);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "light.brightness", """{"kind":2,"numberValue":500}""", clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "light.isOn", """{"kind":0,"boolValue":true}""", clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var result = await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id);

        result.DispatchedActionCount.Should().Be(1);
        plugin.ReceivedCommands.Single().Command.Values.Select(v => v.Key).Should().Equal("light.isOn");
        var skipped = result.SkippedActions.Should().ContainSingle().Subject;
        skipped.CapabilityKey.Should().Be("light.brightness");
        skipped.Code.Should().Be(DeviceModelFindingCodes.CapabilityValueDomainChanged);
    }

    [Fact]
    public async Task ActivateScene_without_control_denies_every_action_of_the_device_without_naming_a_code()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_without_control_denies_every_action_of_the_device_without_naming_a_code));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock);
        var user = harness.CreateUserWithoutDeviceControl();

        var deviceId = harness.AddDevice(
            externalId: "0xSTRIPDENIED",
            deviceType: "Outlet",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Outlet,
                [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, Controllable: true, "Channels")
                {
                    Channels = [new ChannelDeclaration(0, "a", "One")],
                }]),
            out var plugin);

        var scene = new Scene(Guid.NewGuid(), "Strip", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions: false);
        AddToggle(scene, deviceId, "outlet.channels[0].isOn", clock);
        AddToggle(scene, deviceId, "outlet.channels[3].isOn", clock);
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var result = await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id);

        result.DispatchedActionCount.Should().Be(0);
        result.SkippedActions.Should().HaveCount(2).And.OnlyContain(s => s.Reason == SkippedSceneActionReason.DeviceAccessDenied && s.Code == null);
        plugin.ReceivedCommands.Should().BeEmpty();
    }

    [Fact]
    public async Task ActivateScene_with_every_action_refused_dispatches_nothing_and_reports_each()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_with_every_action_refused_dispatches_nothing_and_reports_each));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock);
        var user = harness.CreateHouseholdMember();

        var deviceId = harness.AddDevice(
            externalId: "0xSTRIPGONE",
            deviceType: "Outlet",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Outlet,
                [new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, Controllable: true, "Channels")
                {
                    Channels = [new ChannelDeclaration(0, "a", "One")],
                }]),
            out var plugin);

        var scene = new Scene(Guid.NewGuid(), "Strip", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions: true);
        AddToggle(scene, deviceId, "outlet.channels[4].isOn", clock);
        AddToggle(scene, deviceId, "outlet.channels[5].isOn", clock);
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var result = await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id);

        result.DispatchedActionCount.Should().Be(0);
        result.SkippedActions.Should().HaveCount(2).And.OnlyContain(s => s.Code == DeviceModelFindingCodes.ChannelMissing);
        plugin.ReceivedCommands.Should().BeEmpty();
        await dbContext.FlushCommandLogAsync();
        dbContext.DeviceCommandLogs.Should().BeEmpty();
    }

    [Fact]
    public async Task ActivateScene_commands_devices_concurrently_without_sharing_a_db_context()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_commands_devices_concurrently_without_sharing_a_db_context));
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock);
        var user = harness.CreateHouseholdMember();

        var lockDescriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Lock,
            new[] { new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: new[] { "locked", "unlocked" }) });
        var lightId = harness.AddDevice(
            externalId: "0xLIGHT",
            deviceType: "Light",
            descriptor: new CapabilityAvailabilityDescriptor(
                DeviceType.Light,
                new[]
                {
                    new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Is on"),
                    new CapabilityAvailability("light.brightness", CapabilityKind.Number, Controllable: true, "Brightness", Unit: "percent", Min: 0, Max: 100),
                    new CapabilityAvailability("light.colorTemperature", CapabilityKind.Number, Controllable: true, "Color temperature", Unit: "kelvin", Min: 1000, Max: 12000),
                }),
            out var lightPlugin);
        var lockAId = harness.AddDevice("0xLOCKA", "Lock", lockDescriptor, out var lockAPlugin);
        var lockBId = harness.AddDevice("0xLOCKB", "Lock", lockDescriptor, out var lockBPlugin);

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var allIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        foreach (var plugin in new[] { lightPlugin, lockAPlugin, lockBPlugin })
        {
            plugin.BeforeSendReturns = async ct =>
            {
                if (Interlocked.Increment(ref entered) == 3)
                {
                    allIn.TrySetResult();
                }

                await allIn.Task.WaitAsync(ct);
            };
        }

        var scene = new Scene(Guid.NewGuid(), "All at once", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions: true);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, lightId, "light.colorTemperature", """{"kind":2,"numberValue":3000}""", clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, lightId, "light.isOn", """{"kind":0,"boolValue":true}""", clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, lightId, "light.brightness", """{"kind":2,"numberValue":40}""", clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, lockAId, "lock.lockState", """{"kind":1,"tokenValue":"locked"}""", clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, lockBId, "lock.lockState", """{"kind":1,"tokenValue":"locked"}""", clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var result = await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id, guard.Token);

        result.DispatchedActionCount.Should().Be(5);
        result.SkippedActions.Should().BeEmpty();
        lockAPlugin.ReceivedCommands.Should().ContainSingle();
        lockBPlugin.ReceivedCommands.Should().ContainSingle();
        lightPlugin.ReceivedCommands.Single().Command.Values.Select(v => v.Key)
            .Should().Equal("light.colorTemperature", "light.isOn", "light.brightness");
        await dbContext.FlushCommandLogAsync();
        dbContext.DeviceCommandLogs.AsNoTracking().Where(e => new[] { lightId, lockAId, lockBId }.Contains(e.LogicalDeviceId))
            .Select(e => e.Status).ToList().Should().HaveCount(3).And.OnlyContain(status => status == CommandExecutionStatus.Accepted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ActivateScene_runs_the_same_statements_for_eight_devices_as_for_one_and_audits_nothing(bool bypassExecutorPermissions)
    {
        var one = await ActivationStatementsAsync(1, bypassExecutorPermissions);
        var eight = await ActivationStatementsAsync(8, bypassExecutorPermissions);

        eight.Should().Be(one);
    }

    private static async Task<int> ActivationStatementsAsync(int devices, bool bypassExecutorPermissions)
    {
        await using var dbContext = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));
        var harness = new Harness(dbContext, clock, countsEveryStatement: true);
        var user = harness.CreateHouseholdMember();
        var scene = new Scene(Guid.NewGuid(), "Lock Up", null, null, null, true, user.Id, clock.UtcNow, bypassExecutorPermissions);
        var plugins = new List<RecordingScenePlugin>();
        for (var index = 0; index < devices; index++)
        {
            var deviceId = harness.AddDevice(
                $"lock-{index}",
                "Lock",
                new CapabilityAvailabilityDescriptor(
                    DeviceType.Lock,
                    [new CapabilityAvailability("lock.lockState", CapabilityKind.Enum, Controllable: true, "Lock state", AllowedTokens: ["locked", "unlocked"])]),
                out var plugin);
            plugins.Add(plugin);
            scene.AddDeviceAction(new SceneDeviceAction(
                Guid.NewGuid(), scene.Id, deviceId, "lock.lockState", """{"kind":1,"tokenValue":"locked"}""", clock.UtcNow));
        }

        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var before = harness.DeviceStatements.Total;
        var result = await harness.SceneService.ActivateSceneAsync(user.Id, scene.Id);
        await dbContext.FlushCommandLogAsync();

        result.DispatchedActionCount.Should().Be(devices);
        plugins.Should().AllSatisfy(plugin => plugin.ReceivedCommands.Should().ContainSingle());
        harness.Audit.ReceivedCalls().Should().BeEmpty();
        (await dbContext.AuditEntries.AsNoTracking().CountAsync()).Should().Be(0);
        (await dbContext.DeviceCommandLogs.AsNoTracking().CountAsync()).Should().Be(devices);
        return harness.DeviceStatements.Total - before;
    }

    private static void AddToggle(Scene scene, Guid deviceId, string key, TestClock clock) =>
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, key, """{"kind":0,"boolValue":true}""", clock.UtcNow));

    private sealed class Harness
    {
        private readonly ReeveDbContext dbContext;
        private readonly TestClock clock;
        private readonly IPluginInstanceManager manager = Substitute.For<IPluginInstanceManager>();

        public Harness(ReeveDbContext dbContext, TestClock clock, bool countsEveryStatement = false)
        {
            this.dbContext = dbContext;
            this.clock = clock;

            var access = new Lazy<AccessState>(() => AccessViews.Read(dbContext));
            var home = new Lazy<HomeConfig>(() => HomeConfigs.Read(dbContext));
            if (countsEveryStatement)
            {
                TestCommandLogs.Use(dbContext, TestCommandLogs.Over(() => SiblingOptions(dbContext)));
            }

            var services = new ServiceCollection();
            services.AddScoped(_ => CreateSiblingContext(dbContext));
            services.AddScoped(sp =>
            {
                var scopedContext = sp.GetRequiredService<ReeveDbContext>();
                var accessView = countsEveryStatement ? AccessViews.Of(access.Value) : AccessViews.Over(scopedContext);
                var homeConfig = countsEveryStatement ? HomeConfigs.Of(home.Value) : HomeConfigs.Over(scopedContext);
                var deviceAuthz = new AuthorizationService(scopedContext, accessView, homeConfig, clock);
                var deviceAccessor = Substitute.For<ICurrentUserAccessor>();
                return new DeviceService(
                    scopedContext,
                    clock,
                    manager,
                    new NoOpNotifier(),
                    TestDomainMetrics.Create(),
                    TestCommandLogs.For(dbContext),
                    authorizationService: deviceAuthz,
                    currentUserAccessor: deviceAccessor,
                    accessContexts: new DeviceAccessContextProvider(accessView, deviceAuthz, deviceAccessor, homeConfig,
                        Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceAccessContextProvider>.Instance),
                    ptzQuietWindow: NSubstitute.Substitute.For<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(),
                    logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Devices.DeviceService>.Instance, sessionLoss: TestSessionLoss.None(), liveStates: new FakeLiveDeviceStates(), pluginConfig: PluginViews.Over(scopedContext));
            });
            services.AddScoped<IDeviceService>(sp => sp.GetRequiredService<DeviceService>());
            services.AddScoped<IPrivilegedDeviceCommandDispatcher>(sp => sp.GetRequiredService<DeviceService>());
            services.AddScoped<ICommandAssignmentPreflight>(sp => sp.GetRequiredService<DeviceService>());
            var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

            SceneService = new SceneService(countsEveryStatement ? CreateSiblingContext(dbContext) : dbContext, clock, Substitute.For<IDeviceService>(), Audit,
                Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), logger: Logger,
                scopeFactory: scopeFactory, modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>());
        }

        private ReeveDbContext CreateSiblingContext(ReeveDbContext source) => new(SiblingOptions(source));

        private DbContextOptions<ReeveDbContext> SiblingOptions(ReeveDbContext source) =>
            new DbContextOptionsBuilder<ReeveDbContext>()
                .UseNpgsql(source.Database.GetConnectionString())
                .UseTimescaleDb()
                .AddInterceptors(DeviceStatements)
                .Options;

        public CommandCounter DeviceStatements { get; } = new();

        public IAuditWriter Audit { get; } = Substitute.For<IAuditWriter>();

        public SceneService SceneService { get; }

        public RecordingLogger<SceneService> Logger { get; } = new();

        public User CreateHouseholdMember()
        {
            var user = new User(Guid.NewGuid(), "member", "Household Member", "member@example.com", UserStatus.Active, false);
            dbContext.Users.Add(user);
            dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, clock.UtcNow));
            dbContext.SaveChanges();
            return user;
        }

        public User CreateUserWithoutDeviceControl()
        {
            var user = new User(Guid.NewGuid(), "guest", "No Control", "guest@example.com", UserStatus.Active, false);
            dbContext.Users.Add(user);
            dbContext.SaveChanges();
            return user;
        }

        public Guid AddDevice(
            string externalId,
            string deviceType,
            CapabilityAvailabilityDescriptor descriptor,
            out RecordingScenePlugin plugin,
            bool supportsTypedCommands = true)
        {
            var deviceId = Guid.NewGuid();
            var instanceId = Guid.NewGuid();
            var device = LogicalDeviceTestBuilder.AddLogicalDevice(
                dbContext, deviceId, externalId, $"Device {externalId}", deviceType, null,
                DeviceAvailability.Online, clock.UtcNow, pluginInstanceId: instanceId);

            var activeSourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
            var descriptorDoc = JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);
            dbContext.DeviceCurrentStates.Add(new DeviceCurrentState(activeSourceId, null, clock.UtcNow, clock.UtcNow, capabilityDescriptorJson: descriptorDoc));
            dbContext.SaveChanges();

            plugin = new RecordingScenePlugin(supportsTypedCommands);
            manager.GetInputPlugin(instanceId).Returns(plugin);
            manager.GetPluginTypeId(instanceId).Returns("test.plugin");
            return deviceId;
        }
    }

    private sealed class NoOpNotifier : IDeviceRealtimeNotifier
    {
        public Task NotifyDeviceStateChangedAsync(DeviceStateChangedEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task NotifyDeviceSourceStateChangedAsync(DeviceSourceStateChangedEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task NotifyDeviceDefinitionChangedAsync(DeviceDefinitionChangedEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task NotifyDeviceAvailabilityChangedAsync(DeviceAvailabilityChangedEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task NotifyDeviceCommandStatusChangedAsync(DeviceCommandStatusChangedEvent payload, Guid? requestedByUserId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task NotifyDeviceEventOccurredAsync(Reeve.Contracts.DeviceEventOccurredEvent payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RecordingScenePlugin(bool supportsTypedCommands) : IInputPlugin
    {
        private readonly List<(string SourceId, DeviceCommand Command)> receivedCommands = [];

        public IReadOnlyList<(string SourceId, DeviceCommand Command)> ReceivedCommands
        {
            get
            {
                lock (receivedCommands)
                {
                    return receivedCommands.ToList();
                }
            }
        }

        public bool SupportsTypedCommands => supportsTypedCommands;

        public Exception? ThrowOnSend { get; set; }

        public Func<CancellationToken, Task>? BeforeSendReturns { get; set; }

        public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
        {
            if (ThrowOnSend is not null)
            {
                throw ThrowOnSend;
            }

            lock (receivedCommands)
            {
                receivedCommands.Add((deviceSourceId, command));
            }

            if (BeforeSendReturns is not null)
            {
                await BeforeSendReturns(cancellationToken);
            }
        }

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Scene activation must route through the canonical (typed) command overload.");

        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Message)> entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (entries)
                {
                    return entries.ToList();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            AddEntry((logLevel, formatter(state, exception)));

        private void AddEntry((LogLevel Level, string Message) entry)
        {
            lock (entries)
            {
                entries.Add(entry);
            }
        }
    }
}
