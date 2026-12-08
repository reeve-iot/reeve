using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using IDeviceAccessChangeSource = Reeve.Application.Devices.IDeviceAccessChangeSource;
using Reeve.Application.Integrations;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Adapters.Protocol;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.PluginAbstractions.Cameras;
using Reeve.Tests.Shared;
using Xunit;
namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed partial class MatterBridgeIntegrationHostTests
{
    private static TypedDeviceSummaryResponse ShownAs(TypedDeviceSummaryResponse d, Reeve.Contracts.Devices.BasicTilePresentation p) =>
        d with { BasicTilePreferences = new Reeve.Contracts.Devices.BasicTilePreferencesDto("auto", Reeve.Contracts.Devices.BasicTileStateLineDto.Auto, Reeve.Contracts.Devices.BasicTileVisibility.Auto) { PresentsAs = p } };

    private static JsonDocument ExposedWithAppliedKind(string? appliedAutoKind) =>
        JsonDocument.Parse($$"""{ "isExposed": true, "{{MatterBridgeWellKnownIds.AppliedAutoOnOffKindKey}}": {{(appliedAutoKind is null ? "null" : $"\"{appliedAutoKind}\"")}} }""");

    private static async Task<List<string?>> ExportedKindsAcrossRebuildsAsync(
        TypedDeviceSummaryResponse device, Func<TypedDeviceSummaryResponse> afterFirstRebuild, Func<JsonDocument> exposure)
    {
        var current = device;
        var read = Substitute.For<IDeviceReadAccess>();
        read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(_ => MatterBridgeFacadeRecords.Of(current));
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(
            new Dictionary<Guid, JsonDocument?> { [device.Id] = exposure() }));
        read.DeviceMetadata.Returns(metadata);
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, []);
        var link = BuildLink(read, Substitute.For<IDeviceControlAccess>(), scenes, exposeCoordinators: false);
        var sent = new List<(string Kind, object? Payload)>();
        link.SetPublishObserverForTest((k, p) => sent.Add((k, p)));

        await link.RebuildOnceAsync(CancellationToken.None);
        current = afterFirstRebuild();
        await link.RebuildOnceAsync(CancellationToken.None);

        return sent.Where(s => s.Kind == MatterBridgeCommandKinds.ExposeSnapshot)
            .Select(s => ((MatterBridgeExposeSnapshot)s.Payload!).Devices.Single().OnOffKind).ToList();
    }

    [Fact]
    public async Task A_shows_as_change_does_not_change_the_exported_type_across_rebuilds()
    {
        var plain = SummaryFor("Lamp socket", DeviceType.Switch);

        var kinds = await ExportedKindsAcrossRebuildsAsync(
            plain, () => ShownAs(plain, Reeve.Contracts.Devices.BasicTilePresentation.Outlet), () => Exposed(true));

        kinds.Should().Equal(null, null);
    }

    [Fact]
    public async Task A_kind_an_operator_applied_is_exported_and_a_later_shows_as_change_leaves_it()
    {
        var plain = SummaryFor("Lamp socket", DeviceType.Switch);

        var kinds = await ExportedKindsAcrossRebuildsAsync(
            ShownAs(plain, Reeve.Contracts.Devices.BasicTilePresentation.Light),
            () => ShownAs(plain, Reeve.Contracts.Devices.BasicTilePresentation.Outlet),
            () => ExposedWithAppliedKind("light"));

        kinds.Should().Equal("light", "light");
    }

    [Fact]
    public async Task A_device_with_no_applied_kind_exports_its_types_default_whatever_its_shows_as_says()
    {
        var shown = ShownAs(SummaryFor("Lamp socket", DeviceType.Switch), Reeve.Contracts.Devices.BasicTilePresentation.Light);

        var kinds = await ExportedKindsAcrossRebuildsAsync(shown, () => shown, () => ExposedWithAppliedKind(null));

        kinds.Should().Equal(null, null);
    }

    [Fact]
    public async Task An_override_beats_the_applied_kind()
    {
        var plain = SummaryFor("Lamp socket", DeviceType.Switch);
        var kinds = await ExportedKindsAcrossRebuildsAsync(plain, () => plain, () => JsonDocument.Parse(
            $$"""{ "isExposed": true, "{{MatterBridgeWellKnownIds.AppliedAutoOnOffKindKey}}": "light", "{{MatterBridgeWellKnownIds.OnOffKindKey}}": "plug" }"""));

        kinds.Should().Equal("plug", "plug");
    }
}
