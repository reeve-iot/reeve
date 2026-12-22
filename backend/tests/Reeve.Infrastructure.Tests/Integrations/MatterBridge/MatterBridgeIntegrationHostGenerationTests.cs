using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed partial class MatterBridgeIntegrationHostTests
{
    private static Task<T> BoundedAsync<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(5));

    private static MatterBridgeOptions LinkOptions() =>
        new(Enabled: true, InstanceId: "matter-bridge-test", BridgeIdentityId: BridgeIdentityId);

    private static FakeGenerationStore PublishedLight(
        TypedDeviceSummaryResponse light, bool exposed = true, MatterBridgeOptions? options = null, PluginGrantState? grants = null)
    {
        var store = new FakeGenerationStore();
        store.Publish(MatterGenerationRig.States(
            MatterGenerationRig.BridgeState(options ?? LinkOptions(), exposed ? [light.Id] : []),
            MatterGenerationRig.DeviceStateOf(light),
            grants ?? MatterGenerationRig.NoGrants()));
        return store;
    }

    private static MatterBridgeIntegrationHost.RunningLink LinkOver(
        IDeviceReadAccess read, FakeGenerationStore generations, PluginGrantTypeState? grantState = null, TimeProvider? time = null) =>
        BuildLink(read, Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>(), false,
            generations: generations, grantState: grantState, time: time);

    private sealed class GatedLightRead
    {
        private readonly TypedDeviceSummaryResponse light;
        private TaskCompletionSource? gate;
        private TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int reads;
        private volatile TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GatedLightRead(TypedDeviceSummaryResponse light)
        {
            this.light = light;
            var read = Substitute.For<IDeviceReadAccess>();
            read.GetVisibleDevicesForUserAsync(BridgeIdentityId, Arg.Any<CancellationToken>()).Returns(_ => ReadAsync());
            Access = read;
        }

        public IDeviceReadAccess Access { get; }
        public bool Visible { get; set; } = true;
        public int Reads => Volatile.Read(ref reads);
        public Task Entered => entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public void HoldNext()
        {
            entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref gate, release);
        }

        public void Release() => release.TrySetResult();

        private async Task<IReadOnlyCollection<Reeve.Contracts.Devices.DeviceSummary>> ReadAsync()
        {
            Interlocked.Increment(ref reads);
            var held = Interlocked.Exchange(ref gate, null);
            if (held is not null)
            {
                entered.TrySetResult();
                await held.Task.ConfigureAwait(false);
            }
            return Visible ? MatterBridgeFacadeRecords.Of(light) : MatterBridgeFacadeRecords.Of();
        }
    }

    [Fact]
    public async Task A_build_from_an_older_matter_bridge_generation_does_not_overwrite_a_gate_built_from_a_newer_one()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var store = PublishedLight(light);
        var gated = new GatedLightRead(light);
        var link = LinkOver(gated.Access, store);
        var recorder = FrameRecorder.Attach(link);

        gated.HoldNext();
        var older = link.RebuildOnceAsync(CancellationToken.None);
        await gated.Entered;
        store.Publish((MatterBridgeReconciler.Type, MatterGenerationRig.BridgeState(LinkOptions())));
        (await BoundedAsync(link.RebuildOnceAsync(CancellationToken.None))).Should().BeTrue();
        gated.Release();

        (await BoundedAsync(older)).Should().BeFalse("its pin was superseded while it read");
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        recorder.States.Should().BeEmpty("the newer gate does not expose the light, and the build must not re-expose it");
        recorder.Snapshots.Should().Be(1);
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task A_build_from_an_older_access_generation_does_not_overwrite_a_gate_built_from_a_newer_one()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var store = PublishedLight(light);
        var gated = new GatedLightRead(light);
        var link = LinkOver(gated.Access, store);
        var recorder = FrameRecorder.Attach(link);

        gated.HoldNext();
        var older = link.RebuildOnceAsync(CancellationToken.None);
        await gated.Entered;
        gated.Visible = false;
        store.Publish((AccessReconciler.Type, MatterGenerationRig.Access()));
        (await BoundedAsync(link.RebuildOnceAsync(CancellationToken.None))).Should().BeTrue();
        gated.Release();

        (await BoundedAsync(older)).Should().BeFalse("the access state it was built on has since moved");
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        recorder.States.Should().BeEmpty("the revoked light stays out of the gate");
        recorder.Snapshots.Should().Be(1);
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task A_refused_build_sends_no_snapshot_and_the_raise_of_the_newer_generation_installs()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var store = PublishedLight(light);
        var gated = new GatedLightRead(light);
        var time = new CountingTime();
        var link = LinkOver(gated.Access, store, time: time);
        var recorder = FrameRecorder.Attach(link);
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await WaitUntilAsync(() => recorder.Snapshots >= 1);

        gated.HoldNext();
        link.RequestRebuild();
        await gated.Entered;
        var timersDuringBuild = time.Timers;
        store.Publish((AccessReconciler.Type, MatterGenerationRig.Access()));
        gated.Release();
        await WaitUntilAsync(() => time.Timers > timersDuringBuild);
        recorder.Snapshots.Should().Be(1, "the refused build sent nothing");

        link.RequestRebuild();
        await WaitUntilAsync(() => recorder.Snapshots >= 2);
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task A_replica_that_does_not_serve_builds_nothing()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var gated = new GatedLightRead(light);
        var link = LinkOver(gated.Access, new FakeGenerationStore());
        var recorder = FrameRecorder.Attach(link);

        (await BoundedAsync(link.RebuildOnceAsync(CancellationToken.None))).Should().BeFalse();

        gated.Reads.Should().Be(0);
        recorder.Snapshots.Should().Be(0);
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task A_generation_with_other_options_leaves_the_gate_to_the_reload()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var store = PublishedLight(light, options: LinkOptions() with { InstanceId = "changed" });
        var gated = new GatedLightRead(light);
        var link = LinkOver(gated.Access, store);
        var recorder = FrameRecorder.Attach(link);

        (await BoundedAsync(link.RebuildOnceAsync(CancellationToken.None))).Should().BeFalse();

        gated.Reads.Should().Be(0);
        recorder.Snapshots.Should().Be(0);
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task Requests_during_a_build_coalesce_into_one_more_build()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var gated = new GatedLightRead(light);
        var time = new CountingTime();
        var link = LinkOver(gated.Access, PublishedLight(light), time: time);
        var recorder = FrameRecorder.Attach(link);
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await WaitUntilAsync(() => recorder.Snapshots >= 1);

        gated.HoldNext();
        link.RequestRebuild();
        await gated.Entered;
        for (var request = 0; request < 5; request++) link.RequestRebuild();
        var timersDuringBuild = time.Timers;
        gated.Release();

        await WaitUntilAsync(() => time.Timers > timersDuringBuild);
        gated.Reads.Should().Be(3, "the five requests made during the second build are one more build");
        recorder.Snapshots.Should().Be(3);
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task An_access_change_rebuilds_and_the_revoked_device_leaves_the_gate()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var gated = new GatedLightRead(light);
        var link = LinkOver(gated.Access, PublishedLight(light));
        var recorder = FrameRecorder.Attach(link);
        var access = new ManualAccessChangeSource();
        await using var host = BuildHostFor(link, access);
        await BoundedAsync(host.StartAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await WaitUntilAsync(() => recorder.Snapshots >= 1);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        recorder.States.Should().ContainSingle();

        gated.Visible = false;
        access.Raise();
        await WaitUntilAsync(() => recorder.Snapshots >= 2);
        recorder.States.Clear();
        await link.PushStateForTestAsync(StateSnapshot(light.Id, online: false), NoCanonicalState, CancellationToken.None);

        recorder.States.Should().BeEmpty();
    }

    [Fact]
    public async Task A_matter_state_signal_requests_a_rebuild_of_the_running_link()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var gated = new GatedLightRead(light);
        var store = PublishedLight(light);
        var link = LinkOver(gated.Access, store);
        var recorder = FrameRecorder.Attach(link);
        var signal = new MatterBridgeStateSignal();
        await using var host = BuildHostFor(link, new ManualAccessChangeSource(), signal, store);
        await BoundedAsync(host.StartAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await WaitUntilAsync(() => recorder.Snapshots >= 1);

        signal.Raise();

        await WaitUntilAsync(() => recorder.Snapshots >= 2);
    }

    [Fact]
    public async Task A_build_from_an_older_device_generation_does_not_overwrite_a_gate_built_from_a_newer_one()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var store = PublishedLight(light);
        var gated = new GatedLightRead(light);
        var link = LinkOver(gated.Access, store);
        var recorder = FrameRecorder.Attach(link);

        gated.HoldNext();
        var older = link.RebuildOnceAsync(CancellationToken.None);
        await gated.Entered;
        store.Publish((DeviceReconciler.Type, MatterGenerationRig.DeviceStateOf(light with { RetiredAtUtc = DateTime.UtcNow })));
        (await BoundedAsync(link.RebuildOnceAsync(CancellationToken.None))).Should().BeTrue();
        gated.Release();

        (await BoundedAsync(older)).Should().BeFalse("the device state it was built on has since moved");
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        recorder.States.Should().BeEmpty("the retired light stays out of the gate");
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task A_build_from_an_older_grant_generation_does_not_overwrite_a_gate_built_from_a_newer_one()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var store = PublishedLight(light);
        var gated = new GatedLightRead(light);
        var link = LinkOver(gated.Access, store);
        var recorder = FrameRecorder.Attach(link);

        gated.HoldNext();
        var older = link.RebuildOnceAsync(CancellationToken.None);
        await gated.Entered;
        gated.Visible = false;
        store.Publish((PluginGrantConvergence.AggregateType, MatterGenerationRig.NoGrants()));
        (await BoundedAsync(link.RebuildOnceAsync(CancellationToken.None))).Should().BeTrue();
        gated.Release();

        (await BoundedAsync(older)).Should().BeFalse("the grant state it was built on has since moved");
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        recorder.States.Should().BeEmpty("the newer gate does not hold the light");
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task A_generation_with_another_grant_leaves_the_gate_to_the_reload()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var store = PublishedLight(light, grants: MatterGenerationRig.GrantedTypes("Light"));
        var gated = new GatedLightRead(light);
        var link = LinkOver(gated.Access, store, MatterGenerationRig.GrantedTypes().KeyState(MatterBridgeWellKnownIds.AdapterType));
        var recorder = FrameRecorder.Attach(link);

        (await BoundedAsync(link.RebuildOnceAsync(CancellationToken.None))).Should().BeFalse("the facade was built from another grant");

        gated.Reads.Should().Be(0);
        recorder.Snapshots.Should().Be(0);
        await BoundedAsync(link.DisposeAsync());
    }
}
