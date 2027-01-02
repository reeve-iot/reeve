using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Scenes;
using Reeve.PluginAbstractions.Devices;
using Xunit;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests.Scenes;

public sealed class SceneTokenSetCaptureTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid DeviceId = Guid.NewGuid();

    [Fact]
    public async Task Capturing_a_vacuum_stores_the_rooms_it_is_set_to_clean()
    {
        var service = SceneServiceWith(new CanonicalCapabilityStateValue(
            CapabilityKind.TokenSet) { Tokens = new[] { "Kuchnia", "Przedpokój" } });

        var definition = await service.GenerateSceneDefinitionFromCurrentStateAsync(
            UserId, new SceneDefinitionRequest(new[] { DeviceId }), CancellationToken.None);

        var action = definition.Actions.Single(a => a.CapabilityKey == "vacuum.selectedAreas");
        var value = JsonSerializer.Deserialize<DeviceCommandValue>(
            action.TargetValueJson, CapabilityDescriptorSerialization.Options);

        value!.Kind.Should().Be(CapabilityKind.TokenSet);
        value.TokensValue.Should().Equal("Kuchnia", "Przedpokój");
    }

    [Fact]
    public async Task Capturing_a_vacuum_set_to_the_whole_home_stores_that_too()
    {
        var service = SceneServiceWith(new CanonicalCapabilityStateValue(
            CapabilityKind.TokenSet) { Tokens = Array.Empty<string>() });

        var definition = await service.GenerateSceneDefinitionFromCurrentStateAsync(
            UserId, new SceneDefinitionRequest(new[] { DeviceId }), CancellationToken.None);

        definition.Actions.Should().ContainSingle(a => a.CapabilityKey == "vacuum.selectedAreas");
    }

    private static SceneService SceneServiceWith(CanonicalCapabilityStateValue state)
    {
        var deviceService = Substitute.For<IDeviceService>();
        deviceService.GetTypedDeviceAsync(UserId, DeviceId, Arg.Any<CancellationToken>())
            .Returns(VacuumDetail(state));

        return new SceneService(
            CreateDb(), StoredViews.Devices(CreateDb()), StoredViews.HeldObjects(CreateDb()),
            NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), Substitute.For<ISystemClock>(), deviceService, Substitute.For<IAuditWriter>(), findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
    }

    private static TypedDeviceDetailResponse VacuumDetail(CanonicalCapabilityStateValue state) =>
        new(DeviceId, "matter/0x7b/1", "Dreame X50", "Vacuum", "Online",
            RoomId: null, RoomName: null, CategoryId: null, CategoryKey: null, CategoryName: null,
            CapturedAtUtc: null, LastSeenAtUtc: null, Freshness: "Fresh", State: null, IsControllable: true,
            Capabilities: [],
            EffectiveAccess: new EffectiveDeviceAccessResponse(
                DeviceId, CanView: true, CanControl: true, ResolutionSource: "test", OverrideMode: null),
            UnmappedProperties: [], RecentCommands: [],
            AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(DeviceType.Vacuum, new[]
            {
                new CapabilityAvailability(
                    "vacuum.selectedAreas", CapabilityKind.TokenSet, Controllable: true, Label: "Selected areas"),
            }),
            CanonicalState: new Dictionary<string, CanonicalCapabilityStateValue?>
            {
                ["vacuum.selectedAreas"] = state,
            });

    private static ReeveDbContext CreateDb() => new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
}
