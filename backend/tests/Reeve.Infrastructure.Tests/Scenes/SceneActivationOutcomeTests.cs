using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Scenes;
using Reeve.PluginAbstractions.Devices;
using Xunit;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Scenes;

public sealed class SceneActivationOutcomeTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
    private readonly IDeviceService devices = Substitute.For<IDeviceService>();
    private readonly IPrivilegedDeviceCommandDispatcher privileged = Substitute.For<IPrivilegedDeviceCommandDispatcher>();
    private readonly ICommandAssignmentPreflight preflight = Substitute.For<ICommandAssignmentPreflight>();
    private readonly Guid userId = Guid.NewGuid();
    private readonly SceneService sut;

    public SceneActivationOutcomeTests()
    {
        preflight.FindRefusedAssignmentsAsync(default, default!, default!, default).ReturnsForAnyArgs(Array.Empty<RefusedCommandAssignment>());
        var services = new ServiceCollection();
        services.AddSingleton(devices);
        services.AddSingleton(privileged);
        services.AddSingleton(preflight);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        sut = new SceneService(db, StoredViews.Devices(db), StoredViews.HeldObjects(db), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, devices, Substitute.For<IAuditWriter>(), Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(),
            Substitute.For<IDeviceModelFindingQuery>(), services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
    }

    public void Dispose() => db.Dispose();

    private static DeviceCommandResponse Answer(Guid deviceId, string status, string? reason = null) =>
        new(Guid.NewGuid(), deviceId, "light.isOn", status, reason, Now, Now);

    private void AddDevice(Guid deviceId) => db.LogicalDevices.Add(new LogicalDevice(
        deviceId, "Light", "Lamp", null, new DeviceSource(Guid.NewGuid(), deviceId.ToString("N"), "Light", null, Now), Now));

    private async Task<Guid> AddSceneAsync(bool bypass, params (Guid DeviceId, string Key)[] actions)
    {
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, userId, Now, bypassExecutorPermissions: bypass);
        foreach (var (deviceId, key) in actions)
        {
            scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, key, """{"kind":0,"boolValue":true}""", Now));
        }

        db.Scenes.Add(scene);
        foreach (var deviceId in actions.Select(action => action.DeviceId).Distinct())
        {
            AddDevice(deviceId);
        }

        await db.SaveChangesAsync();
        return scene.Id;
    }

    [Fact]
    public async Task A_command_the_plugin_did_not_deliver_is_skipped_with_its_reason_and_not_counted_as_dispatched()
    {
        var delivered = Guid.NewGuid();
        var undelivered = Guid.NewGuid();
        devices.SendCanonicalCommandAsync(userId, delivered, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(Answer(delivered, "Accepted"));
        devices.SendCanonicalCommandAsync(userId, undelivered, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(Answer(undelivered, "Failed", "not delivered (outcome=NoSession)"));
        var sceneId = await AddSceneAsync(false, (delivered, "light.isOn"), (undelivered, "light.isOn"), (undelivered, "light.brightness"));

        var result = await sut.ActivateSceneAsync(userId, sceneId);

        result.DispatchedActionCount.Should().Be(1);
        result.SkippedActions.Should().HaveCount(2).And.OnlyContain(s =>
            s.DeviceId == undelivered && s.Reason == SkippedSceneActionReason.CommandFailed
            && s.Detail == "not delivered (outcome=NoSession)" && s.Code == null);
    }

    [Fact]
    public async Task A_bypassing_scene_also_skips_a_command_the_plugin_did_not_deliver()
    {
        var deviceId = Guid.NewGuid();
        privileged.SendCanonicalCommandBypassingAccessAsync(Arg.Any<Guid>(), deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(Answer(deviceId, "Failed", "adapter refused"));
        var sceneId = await AddSceneAsync(true, (deviceId, "light.isOn"));

        var result = await sut.ActivateSceneAsync(userId, sceneId);

        result.DispatchedActionCount.Should().Be(0);
        result.SkippedActions.Should().ContainSingle().Which.Reason.Should().Be(SkippedSceneActionReason.CommandFailed);
    }

    [Fact]
    public async Task A_device_with_no_active_source_is_skipped_as_offline()
    {
        var offline = Guid.NewGuid();
        devices.SendCanonicalCommandAsync(userId, offline, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Throws(new DeviceOfflineCommandException());
        var sceneId = await AddSceneAsync(false, (offline, "light.isOn"));

        var result = await sut.ActivateSceneAsync(userId, sceneId);

        result.DispatchedActionCount.Should().Be(0);
        var skip = result.SkippedActions.Should().ContainSingle().Subject;
        skip.Reason.Should().Be(SkippedSceneActionReason.DeviceOffline);
        skip.Detail.Should().Contain("offline");
    }

    [Fact]
    public async Task Any_other_refusal_stays_a_validation_rejection()
    {
        var deviceId = Guid.NewGuid();
        devices.SendCanonicalCommandAsync(userId, deviceId, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Throws(new InvalidDeviceCommandException("The plugin instance for this device is not running."));
        var sceneId = await AddSceneAsync(false, (deviceId, "light.isOn"));

        var result = await sut.ActivateSceneAsync(userId, sceneId);

        result.SkippedActions.Should().ContainSingle().Which.Reason.Should().Be(SkippedSceneActionReason.ValidationRejected);
    }

    [Fact]
    public async Task A_device_the_command_path_no_longer_finds_is_skipped_as_removed_and_the_others_still_go_out()
    {
        var kept = Guid.NewGuid();
        var removed = Guid.NewGuid();
        preflight.FindRefusedAssignmentsAsync(Arg.Any<Guid?>(), Arg.Is<LogicalDevice>(device => device.Id == removed), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Throws(new DeviceNotFoundException(removed));
        devices.SendCanonicalCommandAsync(userId, kept, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(Answer(kept, "Accepted"));
        var sceneId = await AddSceneAsync(false, (kept, "light.isOn"), (removed, "light.isOn"), (removed, "light.brightness"));

        var result = await sut.ActivateSceneAsync(userId, sceneId);

        result.DispatchedActionCount.Should().Be(1);
        result.SkippedActions.Should().HaveCount(2).And.OnlyContain(s => s.DeviceId == removed && s.Reason == SkippedSceneActionReason.DeviceNotFound);
        await devices.DidNotReceive().SendCanonicalCommandAsync(Arg.Any<Guid>(), removed, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_device_missing_from_the_one_read_is_skipped_as_removed_without_being_checked()
    {
        var gone = Guid.NewGuid();
        var scene = new Scene(Guid.NewGuid(), "Gone", null, null, null, true, userId, Now, bypassExecutorPermissions: false);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, gone, "light.isOn", """{"kind":0,"boolValue":true}""", Now));
        db.Scenes.Add(scene);
        await db.SaveChangesAsync();

        var result = await sut.ActivateSceneAsync(userId, scene.Id);

        result.SkippedActions.Should().ContainSingle().Which.Reason.Should().Be(SkippedSceneActionReason.DeviceNotFound);
        preflight.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_water_heater_scene_that_stores_a_boost_still_applies_its_target_temperature()
    {
        var heater = Guid.NewGuid();
        var scene = new Scene(Guid.NewGuid(), "Hot", null, null, null, true, userId, Now, bypassExecutorPermissions: false);
        foreach (var value in new[]
        {
            DeviceCommandValue.Toggle("waterheater.boost", true),
            DeviceCommandValue.Number("waterheater.targetTemperature", 55),
        })
        {
            scene.AddDeviceAction(new SceneDeviceAction(
                Guid.NewGuid(), scene.Id, heater, value.Key, System.Text.Json.JsonSerializer.Serialize(value), Now));
        }

        db.Scenes.Add(scene);
        AddDevice(heater);
        await db.SaveChangesAsync();
        preflight.FindRefusedAssignmentsAsync(Arg.Any<Guid?>(), Arg.Is<LogicalDevice>(device => device.Id == heater), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<CanonicalDeviceCommandRequest>().Values!
                .Select((value, index) => (value, index))
                .Where(entry => entry.value.Key == "waterheater.boost")
                .Select(entry => new RefusedCommandAssignment(entry.index, "Boost needs a duration.", null))
                .ToList());
        CanonicalDeviceCommandRequest? sent = null;
        devices.SendCanonicalCommandAsync(userId, heater, Arg.Do<CanonicalDeviceCommandRequest>(request => sent = request), Arg.Any<CancellationToken>())
            .Returns(Answer(heater, "Accepted"));

        var result = await sut.ActivateSceneAsync(userId, scene.Id);

        sent!.Values!.Select(value => value.Key).Should().Equal("waterheater.targetTemperature");
        result.DispatchedActionCount.Should().Be(1);
        result.SkippedActions.Should().ContainSingle().Which.CapabilityKey.Should().Be("waterheater.boost");
    }
}
