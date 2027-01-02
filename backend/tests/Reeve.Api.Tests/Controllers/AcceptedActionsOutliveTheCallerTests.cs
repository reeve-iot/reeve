using Reeve.Tests.Shared;
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Api.Http;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Household;
using Reeve.Application.Locations;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Scenes;
using Reeve.PluginAbstractions.Devices;
using Xunit;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Api.Tests.Controllers;

public sealed class AcceptedActionsOutliveTheCallerTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    private readonly CancellationTokenSource caller = new();
    private readonly Guid userId = Guid.NewGuid();
    private readonly ControllerContext context;

    public AcceptedActionsOutliveTheCallerTests()
    {
        context = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestAborted = caller.Token,
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test")),
            },
        };
    }

    public void Dispose() => caller.Dispose();

    private static DeviceCommandResponse Accepted(Guid deviceId) =>
        new(Guid.NewGuid(), deviceId, "light.isOn", "Accepted", null, Now, Now);

    private async Task<DeviceCommandResponse> TakeAfterTheCallerLeftAsync(CancellationToken limit)
    {
        await caller.CancelAsync();
        limit.ThrowIfCancellationRequested();
        return Accepted(Guid.NewGuid());
    }

    [Fact]
    public async Task A_scene_whose_caller_leaves_after_the_first_device_still_commands_every_device()
    {
        await using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var deviceIds = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid()).ToList();
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, userId, Now, bypassExecutorPermissions: false);
        foreach (var deviceId in deviceIds)
        {
            db.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Lamp", null,
                new DeviceSource(Guid.NewGuid(), deviceId.ToString("N"), "Light", null, Now), Now));
            scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "light.isOn", """{"kind":0,"boolValue":true}""", Now));
        }

        db.Scenes.Add(scene);
        await db.SaveChangesAsync();

        var commanded = new ConcurrentBag<Guid>();
        var devices = Substitute.For<IDeviceService>();
        devices.SendCanonicalCommandAsync(default, default, default!, default).ReturnsForAnyArgs<Task<DeviceCommandResponse>>(async call =>
        {
            call.ArgAt<CancellationToken>(3).ThrowIfCancellationRequested();
            commanded.Add(call.ArgAt<Guid>(1));
            await caller.CancelAsync();
            return Accepted(call.ArgAt<Guid>(1));
        });
        var preflight = Substitute.For<ICommandAssignmentPreflight>();
        preflight.FindRefusedAssignmentsAsync(default, default!, default!, default).ReturnsForAnyArgs(Array.Empty<RefusedCommandAssignment>());
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        await using var services = new ServiceCollection().AddSingleton(devices).AddSingleton(preflight).BuildServiceProvider();
        var scenes = new SceneService(db, StoredViews.Devices(db), StoredViews.HeldObjects(db), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, devices, Substitute.For<IAuditWriter>(), Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(),
            Substitute.For<IDeviceModelFindingQuery>(), services.GetRequiredService<IServiceScopeFactory>());

        var result = await new ScenesController(scenes) { ControllerContext = context }.ActivateScene(scene.Id);

        caller.IsCancellationRequested.Should().BeTrue();
        commanded.Should().BeEquivalentTo(deviceIds);
        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<SceneActivationResult>()
            .Which.DispatchedActionCount.Should().Be(deviceIds.Count);
    }

    [Theory]
    [InlineData("device canonical")]
    [InlineData("device by-value")]
    [InlineData("device raw")]
    [InlineData("source canonical")]
    [InlineData("source by-value")]
    [InlineData("source raw")]
    public async Task A_device_command_whose_caller_leaves_still_reaches_the_device(string endpoint)
    {
        var devices = Substitute.For<IDeviceService>();
        var sources = Substitute.For<ISourceTargetedCommandDispatcher>();
        devices.SendCanonicalCommandAsync(default, default, default!, default).ReturnsForAnyArgs(call => TakeAfterTheCallerLeftAsync(call.ArgAt<CancellationToken>(3)));
        devices.SendCanonicalCommandFromValuesAsync(default, default, default!, default).ReturnsForAnyArgs(call => TakeAfterTheCallerLeftAsync(call.ArgAt<CancellationToken>(3)));
        devices.SetRawPropertiesAsync(default, default, default!, default).ReturnsForAnyArgs(call => TakeAfterTheCallerLeftAsync(call.ArgAt<CancellationToken>(3)));
        sources.SendCanonicalCommandToSourceAsync(default, default, default!, default).ReturnsForAnyArgs(call => TakeAfterTheCallerLeftAsync(call.ArgAt<CancellationToken>(3)));
        sources.SendCanonicalCommandFromValuesToSourceAsync(default, default, default!, default).ReturnsForAnyArgs(call => TakeAfterTheCallerLeftAsync(call.ArgAt<CancellationToken>(3)));
        sources.SetRawPropertiesOnSourceAsync(default, default, default!, default).ReturnsForAnyArgs(call => TakeAfterTheCallerLeftAsync(call.ArgAt<CancellationToken>(3)));
        var logical = new DevicesController(devices, Substitute.For<IHouseholdService>(), new LeanDeviceListWriter(Options.Create(new JsonOptions())),
            Substitute.For<IDeviceModelFindingQuery>(), Substitute.For<IDeviceModelFindingVisibility>())
        {
            ControllerContext = context,
        };
        var physical = new PhysicalDevicesController(Substitute.For<IPhysicalDeviceService>(), sources, Substitute.For<ILogicalDeviceService>())
        {
            ControllerContext = context,
        };
        var id = Guid.NewGuid();
        var canonical = new CanonicalDeviceCommandRequest(DeviceType.Light, [DeviceCommandValue.Toggle("light.isOn", true)]);
        var values = new Dictionary<string, JsonElement> { ["light.isOn"] = JsonSerializer.SerializeToElement(true) };

        var result = endpoint switch
        {
            "device canonical" => await logical.SendCanonicalCommand(id, canonical),
            "device by-value" => await logical.SendCanonicalCommandByValue(id, new CanonicalCommandByValueRequest(values)),
            "device raw" => await logical.SetRawProperties(id, new RawPropertyWriteRequest(values)),
            "source canonical" => await physical.SendCanonicalCommand(id, canonical),
            "source by-value" => await physical.SendCanonicalCommandByValue(id, new CanonicalCommandByValueRequest(values)),
            "source raw" => await physical.SetRawProperties(id, new RawPropertyWriteRequest(values)),
            _ => throw new ArgumentOutOfRangeException(nameof(endpoint)),
        };

        caller.IsCancellationRequested.Should().BeTrue();
        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task A_location_report_whose_caller_leaves_is_still_recorded()
    {
        var locations = Substitute.For<ILocationService>();
        locations.UpdateLocationAsync(default, default, default!, default)
            .ReturnsForAnyArgs(call => TakeAfterTheCallerLeftAsync(call.ArgAt<CancellationToken>(3)));

        var result = await new LocationsController(locations) { ControllerContext = context }
            .UpdateMyLocation(new UpdateUserLocationRequest(52.5, 13.4, null, null, null, null, Now));

        caller.IsCancellationRequested.Should().BeTrue();
        result.Should().BeOfType<NoContentResult>();
    }
}
