using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge.Reconciling;

public sealed class MatterBridgeReconcilerTests
{
    private static readonly Guid DeviceA = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
    private static readonly Guid DeviceB = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
    private static readonly Guid SceneA = Guid.Parse("00000000-0000-0000-0000-0000000000c1");

    private static MatterBridgeReconciler Reconciler(MatterBridgeStateSignal signal) =>
        new(new ReconcileDbContextFactory(Options.Create(new ClusterOptions()), Substitute.For<IServiceProvider>()), signal);

    private static JsonDocument Blob(string json) => JsonDocument.Parse(json);

    [Fact]
    public void Only_a_device_flagged_exposed_is_part_of_the_state_with_its_matter_overrides()
    {
        using var exposed = Blob($$"""{"isExposed":true,"{{MatterBridgeWellKnownIds.ExportedNameKey}}":"Kitchen","{{MatterBridgeWellKnownIds.OnOffKindKey}}":" Plug ","{{MatterBridgeWellKnownIds.AppliedAutoOnOffKindKey}}":"light"}""");
        using var hidden = Blob("""{"isExposed":false}""");
        using var unflagged = Blob("""{"other":1}""");

        var found = MatterBridgeStateLoader.ExposureOf(exposed);

        found.Should().Be(new MatterDeviceExposure("Kitchen", "plug", "light"));
        MatterBridgeStateLoader.ExposureOf(hidden).Should().BeNull();
        MatterBridgeStateLoader.ExposureOf(unflagged).Should().BeNull();
    }

    [Theory]
    [InlineData("""[true]""")]
    [InlineData("""true""")]
    [InlineData("""{"isExposed":"true"}""")]
    [InlineData("""{"isExposed":1}""")]
    public void A_blob_that_is_not_an_object_flagging_exposed_true_is_not_exposed(string json)
    {
        using var document = Blob(json);

        MatterBridgeStateLoader.ExposureOf(document).Should().BeNull();
    }

    [Fact]
    public void A_missing_blob_is_not_exposed_and_blank_overrides_are_ignored()
    {
        using var blank = Blob($$"""{"isExposed":true,"{{MatterBridgeWellKnownIds.ExportedNameKey}}":"  ","{{MatterBridgeWellKnownIds.OnOffKindKey}}":"toaster","{{MatterBridgeWellKnownIds.AppliedAutoOnOffKindKey}}":"toaster"}""");

        MatterBridgeStateLoader.ExposureOf(null).Should().BeNull();
        MatterBridgeStateLoader.ExposureOf(blank).Should().Be(new MatterDeviceExposure(null, null, null));
    }

    [Fact]
    public void The_state_holds_the_options_the_exposed_devices_and_the_exported_scenes_by_id()
    {
        var options = new MatterBridgeOptions(Enabled: true, InstanceId: "stored");

        var state = MatterBridgeState.Build(new MatterBridgeRows(
            options,
            [new MatterDeviceRow(DeviceA, new MatterDeviceExposure("A", null, null)), new MatterDeviceRow(DeviceB, new MatterDeviceExposure(null, "light", null))],
            [new MatterSceneRow(SceneA, "Evening", false)]));

        state.Options.Should().Be(options);
        state.ExposedDevices.Keys.Should().BeEquivalentTo([DeviceA, DeviceB]);
        state.ExposedDevices[DeviceA].ExportedName.Should().Be("A");
        state.ExportedScenes[SceneA].Should().Be(new MatterSceneExposure("Evening", false));
    }

    [Fact]
    public void Without_a_stored_options_row_the_state_serves_the_defaults()
    {
        var state = MatterBridgeState.Build(new MatterBridgeRows(null, [], []));

        state.Options.Should().Be(new MatterBridgeOptions());
        state.ExposedDevices.Should().BeEmpty();
        state.ExportedScenes.Should().BeEmpty();
    }

    [Fact]
    public void Deferred_work_of_every_generation_raises_the_signal_and_installs_nothing()
    {
        var signal = new MatterBridgeStateSignal();
        var raised = 0;
        using var subscription = signal.Subscribe(() => raised++);
        var reconciler = Reconciler(signal);
        var store = new FakeGenerationStore();
        var older = MatterBridgeState.Build(new MatterBridgeRows(null, [], []));
        var olderGeneration = store.Publish((MatterBridgeReconciler.Type, older));
        var newer = MatterBridgeState.Build(new MatterBridgeRows(null, [], []));
        store.Publish((MatterBridgeReconciler.Type, newer));

        reconciler.ResultOf(older).Deferred!(olderGeneration, CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
        reconciler.ResultOf(newer).Deferred!(store.Current!, CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();

        raised.Should().Be(2, "a superseded generation still asks the owner to rebuild from the pin");
        store.Activations.Should().Be(0);
    }
}
