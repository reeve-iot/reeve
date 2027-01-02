using System.Collections.Frozen;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Contracts.Changes;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.MatterBridge.Protocol;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed partial class MatterBridgeIntegrationHostTests
{
    private static Task<T> BoundedAsync<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(5));

    private static MatterBridgeOptions LinkOptions() =>
        new(Enabled: true, InstanceId: "matter-bridge-test", BridgeIdentityId: BridgeIdentityId);

    private static MatterViews ExposedLight(
        TypedDeviceSummaryResponse light, MatterBridgeOptions? options = null, PluginGrantState? grants = null) =>
        MatterViews.Of(
            MatterViews.BridgeState(options ?? LinkOptions(), [light.Id]), MatterViews.DeviceStateOf(light), grants);

    private static MatterBridgeIntegrationHost.RunningLink LinkOver(
        IDeviceReadAccess read, MatterViews views, PluginGrantTypeState? grantState = null, TimeProvider? time = null,
        IMatterBridgeSessionChannel? channel = null, TimeSpan? exposureSpacing = null) =>
        BuildLink(read, Substitute.For<IDeviceControlAccess>(), Substitute.For<ISceneControlAccess>(), false,
            views: views.OfLink, grantState: grantState, time: time, channel: channel, exposureSpacing: exposureSpacing);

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
    public async Task A_replica_that_does_not_serve_builds_nothing()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var gated = new GatedLightRead(light);
        var link = LinkOver(gated.Access, new MatterViews());
        var recorder = FrameRecorder.Attach(link);

        (await BoundedAsync(link.RebuildOnceAsync(CancellationToken.None))).Should().BeFalse();

        gated.Reads.Should().Be(0);
        recorder.Snapshots.Should().Be(0);
        await BoundedAsync(link.DisposeAsync());
    }

    [Fact]
    public async Task A_state_with_other_options_leaves_the_gate_to_the_reload()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var views = ExposedLight(light, options: LinkOptions() with { InstanceId = "changed" });
        var gated = new GatedLightRead(light);
        var link = LinkOver(gated.Access, views);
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
        var link = LinkOver(gated.Access, ExposedLight(light), time: time);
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
        var views = ExposedLight(light);
        var link = LinkOver(gated.Access, views);
        var recorder = FrameRecorder.Attach(link);
        await using var host = BuildHostFor(link, views);
        await BoundedAsync(host.StartAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await WaitUntilAsync(() => recorder.Snapshots >= 1);
        await link.PushStateForTestAsync(StateSnapshot(light.Id), NoCanonicalState, CancellationToken.None);
        recorder.States.Should().ContainSingle();

        gated.Visible = false;
        views.Access.Publish(MatterViews.AccessOfNobody());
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
        var views = ExposedLight(light);
        var link = LinkOver(gated.Access, views);
        var recorder = FrameRecorder.Attach(link);
        var signal = new MatterBridgeStateSignal();
        await using var host = BuildHostFor(link, views, signal);
        await BoundedAsync(host.StartAsync(CancellationToken.None));
        await BoundedAsync(link.StartAsync(CancellationToken.None));
        await WaitUntilAsync(() => recorder.Snapshots >= 1);

        gated.Visible = false;
        signal.Raise();

        await WaitUntilAsync(() => recorder.Snapshots >= 2);
    }

    public enum Dropped { ViewOfAnExposedDevice, EveryView, ViewOfAnotherDevice }

    [Theory]
    [InlineData(Dropped.ViewOfAnExposedDevice, true)]
    [InlineData(Dropped.EveryView, true)]
    [InlineData(Dropped.ViewOfAnotherDevice, false)]
    public async Task A_dropped_device_view_asks_for_a_new_picture_when_it_can_be_of_an_exposed_device(Dropped dropped, bool asks)
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var views = ExposedLight(light);
        var reader = Substitute.For<IMatterBridgeDeviceReader>();
        var link = LinkOver(new GatedLightRead(light).Access, views);
        await using var host = BuildHostFor(link, views, reader: reader);
        await BoundedAsync(host.StartAsync(CancellationToken.None));

        reader.Outdated += Raise.Event<Action<DeviceIngestViewInvalidation>>(dropped switch
        {
            Dropped.ViewOfAnExposedDevice => new DeviceIngestViewInvalidation([light.Id]),
            Dropped.EveryView => new DeviceIngestViewInvalidation([], All: true),
            _ => new DeviceIngestViewInvalidation([Guid.NewGuid()]),
        });

        link.RebuildRequestedForTest.Should().Be(asks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_source_health_change_asks_for_a_new_picture_only_for_an_exposed_device(bool exposed)
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var views = ExposedLight(light);
        var changed = exposed ? light.Id : Guid.NewGuid();
        var source = Guid.NewGuid();
        var clock = new TestClock(DateTimeOffset.UnixEpoch);
        using var cache = new DeviceIngestViewCache(
            (id, _) => Task.FromResult<DeviceIngestView?>(DeviceIngestViewCacheTests.ViewOf(id, source)),
            clock, new FakeDeviceView());
        await cache.GetAsync(changed, CancellationToken.None);
        var reader = new MatterBridgeDeviceReader(
            Substitute.For<IServiceScopeFactory>(), cache, Substitute.For<ILiveDeviceStates>(), clock,
            Options.Create(new AutomationFreshnessOptions()));
        var link = LinkOver(new GatedLightRead(light).Access, views);
        await using var host = BuildHostFor(link, views, reader: reader);
        await BoundedAsync(host.StartAsync(CancellationToken.None));

        await new DeviceIngestViewFollower(() => cache).ApplyAsync(
            [new Change(ChangeKind.Device, changed), new Change(ChangeKind.DeviceSource, source)], CancellationToken.None);

        link.RebuildRequestedForTest.Should().Be(exposed);
    }

    public enum Input { Matter, Devices, Access, Grants }

    [Theory]
    [InlineData(Input.Matter)]
    [InlineData(Input.Devices)]
    [InlineData(Input.Access)]
    [InlineData(Input.Grants)]
    public async Task A_change_during_a_build_is_in_the_gate_after_one_more_build(Input changed)
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var signal = new MatterBridgeStateSignal();
        await using var rig = await RunningLightAsync(light, signal);

        await rig.DuringABuildAsync(() =>
        {
            switch (changed)
            {
                case Input.Matter:
                    rig.Views.Matter.Publish(MatterViews.BridgeState(LinkOptions()));
                    break;
                case Input.Devices:
                    rig.Views.Devices.Publish(MatterViews.DeviceStateOf(light with { RetiredAtUtc = DateTime.UtcNow }));
                    break;
                case Input.Access:
                    rig.Read.Visible = false;
                    rig.Views.Access.Publish(MatterViews.AccessOfNobody());
                    break;
                default:
                    rig.Read.Visible = false;
                    signal.Raise();
                    break;
            }
        });

        rig.Read.Reads.Should().Be(3);
        rig.Link.ExposedVisibleDevicesForTest.Should().BeEmpty();
    }

    [Fact]
    public async Task Changes_right_after_a_picture_are_sent_as_one_picture_once_the_spacing_has_passed()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var spacing = TimeSpan.FromSeconds(1);
        await using var rig = await RunningLightAsync(light, exposureSpacing: spacing);

        await rig.AfterABuildAsync(() => rig.Views.Devices.Publish(MatterViews.DeviceStateOf(light with { FriendlyName = "Reading Lamp" })));
        rig.Views.Devices.Publish(MatterViews.DeviceStateOf(light with { FriendlyName = "Wall Lamp" }));
        rig.Views.Devices.Publish(MatterViews.DeviceStateOf(light with { FriendlyName = "Floor Lamp" }));
        rig.Exposures.Should().ContainSingle();

        await rig.AfterABuildAsync(() => rig.Time.Advance(spacing));

        rig.Exposures.Should().HaveCount(2);
        rig.Exposures[^1].Devices.Should().ContainSingle().Which.FriendlyName.Should().Be("Floor Lamp");
    }

    [Fact]
    public async Task Two_changes_during_a_running_rebuild_lead_to_one_more_rebuild_with_the_newest_state()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        await using var rig = await RunningLightAsync(light);

        await rig.DuringABuildAsync(() =>
        {
            rig.Views.Devices.Publish(MatterViews.DeviceStateOf(light with { FriendlyName = "Reading Lamp" }));
            rig.Views.Devices.Publish(MatterViews.DeviceStateOf(light with { FriendlyName = "Floor Lamp" }));
        });

        rig.Read.Reads.Should().Be(3, "the two changes made during the second build are one more build");
        rig.Exposures[^1].Devices.Should().ContainSingle().Which.FriendlyName.Should().Be("Floor Lamp");
    }

    [Fact]
    public async Task A_change_that_leaves_the_exposure_as_it_was_sends_nothing_and_a_requested_rebuild_sends_it_again()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        await using var rig = await RunningLightAsync(light);

        await rig.AfterABuildAsync(() => rig.Views.Access.Publish(MatterViews.AccessOfNobody()));
        rig.Read.Reads.Should().Be(2);
        rig.Exposures.Should().ContainSingle();

        await rig.AfterABuildAsync(rig.Link.RequestRebuild);
        rig.Exposures.Should().HaveCount(2);
    }

    [Fact]
    public async Task Changes_that_come_faster_than_the_periodic_rebuild_do_not_hold_back_the_periodic_send()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        await using var rig = await RunningLightAsync(light);
        var almostDue = rig.Link.PeriodicRebuildInterval - TimeSpan.FromSeconds(1);

        rig.Time.Advance(almostDue);
        await rig.AfterABuildAsync(() => rig.Views.Access.Publish(MatterViews.AccessOfNobody()));
        rig.Exposures.Should().ContainSingle();

        rig.Time.Advance(almostDue);
        await rig.AfterABuildAsync(() => rig.Views.Access.Publish(MatterViews.AccessOfNobody()));
        rig.Exposures.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_new_bridge_session_is_sent_the_exposure_at_once()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        await using var rig = await RunningLightAsync(light);

        await rig.AfterABuildAsync(rig.Host.OnBridgeSessionOpened);

        rig.Exposures.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_periodic_send_repeats_an_exposure_that_did_not_change()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        await using var rig = await RunningLightAsync(light);

        await rig.AfterABuildAsync(() => rig.Time.Advance(rig.Link.PeriodicRebuildInterval));

        rig.Exposures.Should().HaveCount(2);
        rig.Exposures[1].SequenceNumber.Should().BeGreaterThan(rig.Exposures[0].SequenceNumber!.Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_room_and_an_export_saved_together_reach_the_bridge_in_either_order_of_loading(bool devicesFirst)
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        await using var rig = await RunningLightAsync(light);
        Action devices = () => rig.Views.Devices.Publish(DeviceState.Load(
            [new DeviceRow(light.Id, light.FriendlyName, light.DeviceType, light.RetiredAtUtc, [], RoomName: "Kitchen")]));
        Action matter = () => rig.Views.Matter.Publish(new MatterBridgeState(
            LinkOptions(),
            new[] { light.Id }.ToFrozenDictionary(id => id, _ => new MatterDeviceExposure("Counter", null, null)),
            FrozenDictionary<Guid, MatterSceneExposure>.Empty));

        await rig.AfterABuildAsync(devicesFirst ? devices : matter);
        await rig.AfterABuildAsync(devicesFirst ? matter : devices);

        var sent = rig.Exposures[^1].Devices.Should().ContainSingle().Which;
        sent.RoomName.Should().Be("Kitchen");
        sent.FriendlyName.Should().Be("Counter");
    }

    [Fact]
    public async Task An_exposure_the_bridge_did_not_receive_is_sent_again_with_the_next_change()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        await using var rig = await RunningLightAsync(light, channel: Substitute.For<IMatterBridgeSessionChannel>());

        await rig.AfterABuildAsync(() => rig.Views.Access.Publish(MatterViews.AccessOfNobody()));

        rig.Exposures.Should().HaveCount(2);
    }

    private static async Task<RunningLight> RunningLightAsync(
        TypedDeviceSummaryResponse light, MatterBridgeStateSignal? signal = null, IMatterBridgeSessionChannel? channel = null,
        TimeSpan? exposureSpacing = null)
    {
        var rig = new RunningLight(light, signal, channel, exposureSpacing);
        await BoundedAsync(rig.Host.StartAsync(CancellationToken.None));
        await rig.AfterABuildAsync(() => rig.Link.StartAsync(CancellationToken.None));
        rig.Exposures.Should().ContainSingle();
        return rig;
    }

    private sealed class RunningLight : IAsyncDisposable
    {
        public RunningLight(
            TypedDeviceSummaryResponse light, MatterBridgeStateSignal? signal, IMatterBridgeSessionChannel? channel, TimeSpan? exposureSpacing)
        {
            Read = new GatedLightRead(light);
            Views = ExposedLight(light);
            Link = LinkOver(Read.Access, Views, time: Time, channel: channel, exposureSpacing: exposureSpacing);
            Link.SetPublishObserverForTest((_, payload) =>
            {
                if (payload is MatterBridgeExposeSnapshot exposure) Exposures.Add(exposure);
            });
            Host = BuildHostFor(Link, Views, signal);
        }

        public CountingTime Time { get; } = new();
        public GatedLightRead Read { get; }
        public MatterViews Views { get; }
        public MatterBridgeIntegrationHost.RunningLink Link { get; }
        public MatterBridgeIntegrationHost Host { get; }
        public List<MatterBridgeExposeSnapshot> Exposures { get; } = [];

        public async Task AfterABuildAsync(Action trigger)
        {
            var timers = Time.Timers;
            trigger();
            await WaitUntilAsync(() => Time.Timers > timers);
        }

        public async Task DuringABuildAsync(Action change)
        {
            Read.HoldNext();
            Link.RequestRebuild();
            await Read.Entered;
            await AfterABuildAsync(() =>
            {
                change();
                Read.Release();
            });
        }

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    [Fact]
    public async Task A_state_with_another_grant_leaves_the_gate_to_the_reload()
    {
        var light = SummaryFor("Desk Lamp", DeviceType.Light);
        var views = ExposedLight(light, grants: MatterViews.GrantedTypes("Light"));
        var gated = new GatedLightRead(light);
        var link = LinkOver(gated.Access, views, MatterViews.GrantedTypes().KeyState(MatterBridgeWellKnownIds.AdapterType));
        var recorder = FrameRecorder.Attach(link);

        (await BoundedAsync(link.RebuildOnceAsync(CancellationToken.None))).Should().BeFalse("the facade was built from another grant");

        gated.Reads.Should().Be(0);
        recorder.Snapshots.Should().Be(0);
        await BoundedAsync(link.DisposeAsync());
    }
}
