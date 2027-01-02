using Reeve.Tests.Shared;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Scenes;
using Reeve.PluginAbstractions.Devices;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class SceneActivationBypassRoutingTests
{
    private static readonly TestClock Clock = new(new DateTimeOffset(2026, 6, 4, 12, 0, 0, TimeSpan.Zero));

    private static (SceneService Service, IDeviceService DeviceService, IPrivilegedDeviceCommandDispatcher Privileged)
        CreateService(ReeveDbContext dbContext)
    {
        var deviceService = SceneDispatchScopes.DeliveringDeviceService();
        var privileged = SceneDispatchScopes.DeliveringPrivilegedDispatcher();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), Clock, deviceService, Substitute.For<IAuditWriter>(),
            findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: SceneDispatchScopes.Over(deviceService, privileged, Substitute.For<ICommandAssignmentPreflight>()));
        return (service, deviceService, privileged);
    }

    private static async Task<(Guid UserId, Guid SceneId, Guid DeviceId)> SeedSceneWithActionAsync(
        ReeveDbContext dbContext, bool bypassExecutorPermissions)
    {
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "zigbee/lamp", "Lamp", "Light", null, DeviceAvailability.Online, Clock.UtcNow);

        var scene = new Scene(Guid.NewGuid(), $"Scene {bypassExecutorPermissions}", null, null, null, true, userId, Clock.UtcNow, bypassExecutorPermissions);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "light.isOn", """{"kind":0,"boolValue":true}""", Clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();
        return (userId, scene.Id, deviceId);
    }

    [Fact]
    public async Task Activate_with_bypass_on_dispatches_via_the_privileged_path()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Activate_with_bypass_on_dispatches_via_the_privileged_path));
        var (userId, sceneId, deviceId) = await SeedSceneWithActionAsync(dbContext, bypassExecutorPermissions: true);
        var (service, deviceService, privileged) = CreateService(dbContext);

        var result = await service.ActivateSceneAsync(userId, sceneId);

        result.DispatchedActionCount.Should().Be(1);
        await privileged.Received(1).SendCanonicalCommandBypassingAccessAsync(
            userId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
        await deviceService.DidNotReceive().SendCanonicalCommandAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Activate_with_bypass_off_dispatches_via_the_access_checked_path()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Activate_with_bypass_off_dispatches_via_the_access_checked_path));
        var (userId, sceneId, deviceId) = await SeedSceneWithActionAsync(dbContext, bypassExecutorPermissions: false);
        var (service, deviceService, privileged) = CreateService(dbContext);

        var result = await service.ActivateSceneAsync(userId, sceneId);

        result.DispatchedActionCount.Should().Be(1);
        await deviceService.Received(1).SendCanonicalCommandAsync(
            userId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
        await privileged.DidNotReceive().SendCanonicalCommandBypassingAccessAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Activate_carries_the_code_of_a_dispatch_refusal_to_each_action_of_the_device()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Activate_carries_the_code_of_a_dispatch_refusal_to_each_action_of_the_device));
        var (userId, sceneId, deviceId) = await SeedSceneWithActionAsync(dbContext, bypassExecutorPermissions: false);
        var (service, deviceService, _) = CreateService(dbContext);
        deviceService
            .SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<Reeve.Contracts.DeviceCommandResponse>>(_ => throw new InvalidDeviceCommandException("refused", Reeve.Contracts.Devices.DeviceModelFindingCodes.ChannelMissing));

        var result = await service.ActivateSceneAsync(userId, sceneId);

        result.DispatchedActionCount.Should().Be(0);
        var skipped = result.SkippedActions.Should().ContainSingle().Subject;
        skipped.DeviceId.Should().Be(deviceId);
        skipped.Reason.Should().Be(SkippedSceneActionReason.ValidationRejected);
        skipped.Code.Should().Be(Reeve.Contracts.Devices.DeviceModelFindingCodes.ChannelMissing);
    }

    [Fact]
    public async Task ActivateScene_puts_every_unanswered_device_in_flight_at_once_and_skips_each_as_DeviceTimeout()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_puts_every_unanswered_device_in_flight_at_once_and_skips_each_as_DeviceTimeout));
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var scene = new Scene(Guid.NewGuid(), "Three unanswered", null, null, null, true, userId, Clock.UtcNow, bypassExecutorPermissions: false);
        var deviceIds = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var deviceId = Guid.NewGuid();
            deviceIds.Add(deviceId);
            LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, $"zigbee/lamp-{i}", $"Lamp {i}", "Light", null, DeviceAvailability.Online, Clock.UtcNow);
            scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "light.isOn", """{"kind":0,"boolValue":true}""", Clock.UtcNow));
        }

        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var allIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = deviceIds.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var entered = 0;
        var deviceService = Substitute.For<IDeviceService>();
        deviceService
            .SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<Reeve.Contracts.DeviceCommandResponse>>(async ci =>
            {
                var index = deviceIds.IndexOf(ci.ArgAt<Guid>(1));
                if (Interlocked.Increment(ref entered) == 3)
                {
                    allIn.TrySetResult();
                }

                await allIn.Task.WaitAsync(ci.ArgAt<CancellationToken>(3));
                if (index < 2)
                {
                    await done[index + 1].Task.WaitAsync(ci.ArgAt<CancellationToken>(3));
                }

                done[index].TrySetResult();
                throw new DeviceCommandTimeoutException(ci.ArgAt<Guid>(1), "test", new TimeoutException());
            });
        var preflight = Substitute.For<ICommandAssignmentPreflight>();
        preflight
            .FindRefusedAssignmentsAsync(Arg.Any<Guid?>(), Arg.Any<LogicalDevice>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<RefusedCommandAssignment>>([]));
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), Clock, deviceService, Substitute.For<IAuditWriter>(),
            findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(),
            modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(),
            scopeFactory: SceneDispatchScopes.Over(deviceService, Substitute.For<IPrivilegedDeviceCommandDispatcher>(), preflight));

        var result = await service.ActivateSceneAsync(userId, scene.Id, guard.Token);

        allIn.Task.IsCompletedSuccessfully.Should().BeTrue();
        result.DispatchedActionCount.Should().Be(0);
        result.SkippedActions.Select(a => a.DeviceId).Should().Equal(deviceIds);
        result.SkippedActions.Should().NotBeEmpty().And.OnlyContain(a => a.Reason == SkippedSceneActionReason.DeviceTimeout);
    }

    [Fact]
    public async Task ActivateScene_surfaces_one_devices_db_fault_after_the_others_were_commanded()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_surfaces_one_devices_db_fault_after_the_others_were_commanded));
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var scene = new Scene(Guid.NewGuid(), "One faults", null, null, null, true, userId, Clock.UtcNow, bypassExecutorPermissions: false);
        var deviceIds = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var deviceId = Guid.NewGuid();
            deviceIds.Add(deviceId);
            LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, $"zigbee/lamp-{i}", $"Lamp {i}", "Light", null, DeviceAvailability.Online, Clock.UtcNow);
            scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "light.isOn", """{"kind":0,"boolValue":true}""", Clock.UtcNow));
        }

        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commanded = new System.Collections.Concurrent.ConcurrentBag<Guid>();
        var deviceService = Substitute.For<IDeviceService>();
        deviceService
            .SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<Reeve.Contracts.DeviceCommandResponse>>(async ci =>
            {
                var deviceId = ci.ArgAt<Guid>(1);
                if (deviceId == deviceIds[0])
                {
                    faulted.SetResult();
                    throw new DbUpdateException("boom");
                }

                await faulted.Task;
                ci.ArgAt<CancellationToken>(3).ThrowIfCancellationRequested();
                commanded.Add(deviceId);
                return new Reeve.Contracts.DeviceCommandResponse(Guid.NewGuid(), deviceId, "light.isOn", "Accepted", null, Clock.UtcNow, Clock.UtcNow);
            });
        var preflight = Substitute.For<ICommandAssignmentPreflight>();
        preflight
            .FindRefusedAssignmentsAsync(Arg.Any<Guid?>(), Arg.Any<LogicalDevice>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<RefusedCommandAssignment>>([]));
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), Clock, deviceService, Substitute.For<IAuditWriter>(),
            findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(),
            modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(),
            scopeFactory: SceneDispatchScopes.Over(deviceService, Substitute.For<IPrivilegedDeviceCommandDispatcher>(), preflight));

        var act = () => service.ActivateSceneAsync(userId, scene.Id);

        await act.Should().ThrowExactlyAsync<DbUpdateException>();
        commanded.Should().BeEquivalentTo(deviceIds.Skip(1));
    }

    [Fact]
    public async Task ActivateScene_lists_a_devices_skips_as_parse_then_preflight_then_dispatch_and_devices_in_scene_order()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateScene_lists_a_devices_skips_as_parse_then_preflight_then_dispatch_and_devices_in_scene_order));
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);
        var scene = new Scene(Guid.NewGuid(), "Mixed skips", null, null, null, true, userId, Clock.UtcNow, bypassExecutorPermissions: false);
        var deviceA = Guid.NewGuid();
        var deviceB = Guid.NewGuid();
        foreach (var id in new[] { deviceA, deviceB })
        {
            LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, id, $"zigbee/{id}", $"Lamp {id}", "Light", null, DeviceAvailability.Online, Clock.UtcNow);
        }

        const string valid = """{"kind":0,"boolValue":true}""";
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceA, "a.broken", "null", Clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceA, "a.refused", valid, Clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceA, "a.unanswered", valid, Clock.UtcNow));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceB, "b.unanswered", valid, Clock.UtcNow));
        dbContext.Scenes.Add(scene);
        await dbContext.SaveChangesAsync();

        var deviceService = Substitute.For<IDeviceService>();
        deviceService
            .SendCanonicalCommandAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<Reeve.Contracts.DeviceCommandResponse>>(ci => throw new DeviceCommandTimeoutException(ci.ArgAt<Guid>(1), "test"));
        var preflight = Substitute.For<ICommandAssignmentPreflight>();
        preflight
            .FindRefusedAssignmentsAsync(Arg.Any<Guid?>(), Arg.Any<LogicalDevice>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult<IReadOnlyList<RefusedCommandAssignment>>(
                ci.ArgAt<LogicalDevice>(1).Id == deviceA ? [new RefusedCommandAssignment(0, "refused", null)] : []));
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), Clock, deviceService, Substitute.For<IAuditWriter>(),
            findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(),
            modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(),
            scopeFactory: SceneDispatchScopes.Over(deviceService, Substitute.For<IPrivilegedDeviceCommandDispatcher>(), preflight));

        var result = await service.ActivateSceneAsync(userId, scene.Id);

        result.DispatchedActionCount.Should().Be(0);
        result.SkippedActions.Select(a => (a.CapabilityKey, a.Reason)).Should().Equal(
            ("a.broken", SkippedSceneActionReason.UnparseableValue),
            ("a.refused", SkippedSceneActionReason.ValidationRejected),
            ("a.unanswered", SkippedSceneActionReason.DeviceTimeout),
            ("b.unanswered", SkippedSceneActionReason.DeviceTimeout));
    }
}
