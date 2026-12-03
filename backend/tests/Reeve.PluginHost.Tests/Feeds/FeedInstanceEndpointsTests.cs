using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.PluginHost.Tests.Feeds;

public sealed class FeedInstanceEndpointsTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static Task<PoolRig> StartRigAsync(TaskCompletionSource<FeedSubscribeRequest>? subscribed = null, Action<Reeve.PluginHost.Loading.PoolPluginLoadContext>? contextCreated = null) =>
        PoolRig.StartAsync(
            contextCreated,
            beforeStart: rig =>
            {
                new FeedInstanceEndpoints().Register(rig.Pair.B, rig.Host);
                rig.Pair.A.Handle(
                    FeedTargets.Subscribe,
                    PoolFeedJson.Default.FeedSubscribeRequest,
                    PoolProtocolJson.Default.PoolEmpty,
                    (request, _, _) =>
                    {
                        subscribed?.TrySetResult(request);
                        return Task.FromResult(new PoolEmpty());
                    });
            });

    private static async Task<Guid> CreateInstanceAsync(PoolRig rig, params string[] facades)
    {
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id).With(grant => grant with { Facades = facades }));
        return id;
    }

    private static StateSnapshotWire StateWire() =>
        new(Guid.NewGuid(), "source-1", "{\"on\":true}", DateTimeOffset.UnixEpoch.AddHours(1), DateTimeOffset.UnixEpoch.AddHours(2), new Dictionary<string, string?> { ["power"] = "on", ["mode"] = null });

    private static Task<FeedDeliveryResponse> DeliverStateAsync(PoolRig rig, Guid instanceId, Guid subscriptionId, StateSnapshotWire snapshot, CancellationToken cancellationToken = default) =>
        rig.CallAsync(
            FeedTargets.State,
            new StateDeliveryRequest(instanceId, subscriptionId, snapshot),
            PoolFeedJson.Default.StateDeliveryRequest,
            PoolFeedJson.Default.FeedDeliveryResponse,
            null,
            cancellationToken);

    private static Task<FeedDeliveryResponse> DeliverTypedAsync(PoolRig rig, Guid instanceId, Guid subscriptionId, TypedSnapshotWire snapshot) =>
        rig.CallAsync(
            FeedTargets.Typed,
            new TypedDeliveryRequest(instanceId, subscriptionId, snapshot),
            PoolFeedJson.Default.TypedDeliveryRequest,
            PoolFeedJson.Default.FeedDeliveryResponse,
            null,
            CancellationToken.None);

    private static PoolStateFeeds FeedsOf(PoolRig rig, Guid instanceId) =>
        rig.Host.HostServicesOf(instanceId)!.TryGet<PoolStateFeeds>()!;

    [Fact]
    public async Task A_delivery_for_an_instance_the_pool_does_not_hold_answers_not_known()
    {
        await using var rig = await StartRigAsync();

        var state = await DeliverStateAsync(rig, Guid.NewGuid(), Guid.NewGuid(), StateWire());
        var typed = await DeliverTypedAsync(rig, Guid.NewGuid(), Guid.NewGuid(), new TypedSnapshotWire(Guid.NewGuid(), "s", "light", true, new Dictionary<string, JsonElement>(), DateTimeOffset.UnixEpoch));

        state.Known.Should().BeFalse();
        typed.Known.Should().BeFalse();
    }

    [Fact]
    public async Task A_delivery_for_an_instance_without_devices_read_answers_not_known()
    {
        await using var rig = await StartRigAsync();
        var id = await CreateInstanceAsync(rig);

        var answer = await DeliverStateAsync(rig, id, Guid.NewGuid(), StateWire());

        answer.Known.Should().BeFalse();
    }

    [Fact]
    public async Task A_delivery_for_an_instance_that_never_subscribed_answers_not_known()
    {
        await using var rig = await StartRigAsync();
        var id = await CreateInstanceAsync(rig, HostFacades.DevicesRead);

        var answer = await DeliverStateAsync(rig, id, Guid.NewGuid(), StateWire());

        answer.Known.Should().BeFalse();
    }

    [Fact]
    public async Task A_delivery_after_the_instance_was_disposed_answers_not_known()
    {
        await using var rig = await StartRigAsync();
        var id = await CreateInstanceAsync(rig, HostFacades.DevicesRead);
        await rig.DisposeInstanceAsync(id);

        var answer = await DeliverStateAsync(rig, id, Guid.NewGuid(), StateWire());

        answer.Known.Should().BeFalse();
    }

    [Fact]
    public async Task A_state_delivery_reaches_the_handler_with_every_member()
    {
        var subscribed = new TaskCompletionSource<FeedSubscribeRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await StartRigAsync(subscribed);
        var id = await CreateInstanceAsync(rig, HostFacades.DevicesRead);
        var received = new TaskCompletionSource<DeviceStateSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Task.Run(() => FeedsOf(rig, id).State.Subscribe((snapshot, _) =>
        {
            received.TrySetResult(snapshot);
            return Task.CompletedTask;
        }));
        var request = await subscribed.Task.WaitAsync(Guard);
        var wire = StateWire();

        var answer = await DeliverStateAsync(rig, id, request.SubscriptionId, wire);

        answer.Known.Should().BeTrue();
        request.Kind.Should().Be(FeedKind.State);
        var snapshot = await received.Task.WaitAsync(Guard);
        snapshot.LogicalDeviceId.Should().Be(wire.LogicalDeviceId);
        snapshot.SourceId.Should().Be(wire.SourceId);
        snapshot.StateJson.Should().Be(wire.StateJson);
        snapshot.CapturedAtUtc.Should().Be(wire.CapturedAtUtc);
        snapshot.SourceTimestampUtc.Should().Be(wire.SourceTimestampUtc);
        snapshot.CanonicalState.Should().BeEquivalentTo(wire.CanonicalState);
    }

    [Fact]
    public async Task A_typed_delivery_keeps_its_property_values()
    {
        var subscribed = new TaskCompletionSource<FeedSubscribeRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await StartRigAsync(subscribed);
        var id = await CreateInstanceAsync(rig, HostFacades.DevicesRead);
        var received = new TaskCompletionSource<TypedDeviceSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Task.Run(() => FeedsOf(rig, id).Typed.Subscribe((snapshot, _) =>
        {
            received.TrySetResult(snapshot);
            return Task.CompletedTask;
        }));
        var request = await subscribed.Task.WaitAsync(Guard);
        var properties = new Dictionary<string, JsonElement>
        {
            ["level"] = JsonDocument.Parse("42").RootElement.Clone(),
            ["name"] = JsonDocument.Parse("\"lamp\"").RootElement.Clone(),
            ["nested"] = JsonDocument.Parse("{\"a\":[1,2]}").RootElement.Clone(),
        };
        var wire = new TypedSnapshotWire(Guid.NewGuid(), "source-2", "light", true, properties, DateTimeOffset.UnixEpoch.AddHours(3));

        var answer = await DeliverTypedAsync(rig, id, request.SubscriptionId, wire);

        answer.Known.Should().BeTrue();
        request.Kind.Should().Be(FeedKind.Typed);
        var snapshot = await received.Task.WaitAsync(Guard);
        snapshot.LogicalDeviceId.Should().Be(wire.LogicalDeviceId);
        snapshot.SourceId.Should().Be("source-2");
        snapshot.DeviceType.Should().Be("light");
        snapshot.Online.Should().BeTrue();
        snapshot.CapturedAtUtc.Should().Be(wire.CapturedAtUtc);
        snapshot.Properties["level"].GetInt32().Should().Be(42);
        snapshot.Properties["name"].GetString().Should().Be("lamp");
        snapshot.Properties["nested"].GetRawText().Should().Be("{\"a\":[1,2]}");
    }

    [Fact]
    public async Task A_handler_that_ignores_its_token_does_not_hold_a_cancelled_delivery_call()
    {
        var subscribed = new TaskCompletionSource<FeedSubscribeRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await StartRigAsync(subscribed);
        var id = await CreateInstanceAsync(rig, HostFacades.DevicesRead);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Task.Run(() => FeedsOf(rig, id).State.Subscribe(async (_, _) =>
        {
            entered.TrySetResult();
            await gate.Task;
        }));
        var request = await subscribed.Task.WaitAsync(Guard);
        using var call = new CancellationTokenSource();

        try
        {
            var delivery = DeliverStateAsync(rig, id, request.SubscriptionId, StateWire(), call.Token);
            await entered.Task.WaitAsync(Guard);
            await call.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery.WaitAsync(Guard));
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Fact]
    public async Task A_delivery_for_an_instance_still_being_created_fails_the_call_instead_of_ending_the_subscription()
    {
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await StartRigAsync(contextCreated: _ =>
        {
            entered.TrySetResult();
            gate.Wait(Guard);
        });
        var id = Guid.NewGuid();
        Task creating = rig.CreateAsync(rig.CreateRequest(id).With(grant => grant with { Facades = [HostFacades.DevicesRead] }));

        try
        {
            await entered.Task.WaitAsync(Guard);

            var failure = await Assert.ThrowsAsync<PoolCallException>(() => DeliverStateAsync(rig, id, Guid.NewGuid(), StateWire()));

            failure.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        }
        finally
        {
            gate.Set();
        }

        await creating.WaitAsync(Guard);
        (await DeliverStateAsync(rig, id, Guid.NewGuid(), StateWire())).Known.Should().BeFalse();
    }
}
