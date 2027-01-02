using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Geofences.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Scenes;
using Reeve.Infrastructure.Workflows.Reconciling;
using Xunit;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Scenes;

public sealed class SceneNamesFromMemoryTests : IDisposable
{
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
    private readonly SettableConfigView<DeviceState> devices = new();
    private readonly SceneService sut;

    public SceneNamesFromMemoryTests()
    {
        var held = new HeldObjects(
            devices,
            new SettableConfigView<HelperState>(),
            new SettableConfigView<GeofenceState>(),
            new SettableConfigView<WorkflowDefinitionState>());
        sut = new SceneService(db, devices, held, Substitute.For<IBusinessEvents>(), Substitute.For<ISystemClock>(),
            Substitute.For<IDeviceService>(), Substitute.For<IAuditWriter>(),
            Substitute.For<IObjectFindings>(), Substitute.For<IDeviceModelFindingQuery>(), Substitute.For<IServiceScopeFactory>());
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task A_change_of_a_device_reaches_the_name_the_scene_answers_with_and_its_missing_count()
    {
        var lamp = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null,
            new DeviceSource(Guid.NewGuid(), "lamp", "Light", null, DateTimeOffset.UtcNow), DateTimeOffset.UtcNow);
        db.LogicalDevices.Add(lamp);
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, Guid.NewGuid(), DateTimeOffset.UtcNow);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, lamp.Id, "switch.on",
            """{"kind":"Toggle","boolValue":true}""", DateTimeOffset.UtcNow));
        db.Scenes.Add(scene);
        await db.SaveChangesAsync();

        Hold(lamp.Id, "Lamp");
        (await sut.GetSceneAsync(Guid.Empty, scene.Id)).Actions.Single().DeviceFriendlyName.Should().Be("Lamp");

        Hold(lamp.Id, "Reading lamp");
        (await sut.GetSceneAsync(Guid.Empty, scene.Id)).Actions.Single().DeviceFriendlyName.Should().Be("Reading lamp");
        (await sut.GetScenesAsync(Guid.Empty)).Single().MissingDeviceActionCount.Should().Be(0);

        devices.Set(DeviceState.Load([]));
        (await sut.GetScenesAsync(Guid.Empty)).Single().MissingDeviceActionCount.Should().Be(1);
    }

    private void Hold(Guid id, string name) =>
        devices.Set(DeviceState.Load([new DeviceRow(id, name, "Light", null, [])]));
}
