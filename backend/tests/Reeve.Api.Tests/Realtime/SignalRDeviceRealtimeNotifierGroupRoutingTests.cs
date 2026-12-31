using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Telemetry;
using Reeve.Contracts;

namespace Reeve.Api.Tests.Realtime;

public sealed class SignalRDeviceRealtimeNotifierGroupRoutingTests : IDisposable
{
    private readonly RecordingMeterFactory meterFactory = new();
    private readonly DomainMetrics metrics;
    private readonly IHubClients clients = Substitute.For<IHubClients>();
    private readonly IClientProxy proxy = Substitute.For<IClientProxy>();
    private readonly List<IReadOnlyList<string>> groupSends = [];
    private readonly List<(string Method, object?[] Arguments)> sent = [];

    public SignalRDeviceRealtimeNotifierGroupRoutingTests()
    {
        metrics = new DomainMetrics(meterFactory);
        clients.Groups(Arg.Do<IReadOnlyList<string>>(groups => groupSends.Add(groups.ToArray()))).Returns(proxy);
        clients.Group(Arg.Any<string>()).Returns(proxy);
        proxy.SendCoreAsync(Arg.Do<string>(method => { }), Arg.Do<object?[]>(arguments => sent.Add((string.Empty, arguments))), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
    }

    private static IDeviceViewerSnapshotProvider ViewersProvider(IReadOnlyDictionary<Guid, DeviceViewers> viewers)
    {
        var provider = Substitute.For<IDeviceViewerSnapshotProvider>();
        provider.TryGetViewers(Arg.Any<Guid>()).Returns(call => viewers.GetValueOrDefault(call.Arg<Guid>()));
        return provider;
    }

    private SignalRDeviceRealtimeNotifier CreateNotifier(IReadOnlyDictionary<Guid, DeviceViewers> snapshot)
    {
        var hubContext = Substitute.For<IHubContext<DeviceUpdatesHub>>();
        hubContext.Clients.Returns(clients);

        return new SignalRDeviceRealtimeNotifier(hubContext, ViewersProvider(snapshot), metrics);
    }

    [Fact]
    public async Task State_change_is_sent_once_to_exactly_the_authorized_users_groups()
    {
        var deviceId = Guid.NewGuid();
        var otherDeviceId = Guid.NewGuid();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var carol = Guid.NewGuid();

        var notifier = CreateNotifier(new Dictionary<Guid, DeviceViewers>
        {
            [deviceId] = DeviceViewers.From([alice, bob]),
            [otherDeviceId] = DeviceViewers.From([carol]),
        });

        var payload = new DeviceStateChangedEvent(deviceId, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh");
        await notifier.NotifyDeviceStateChangedAsync(payload);

        groupSends.Should().ContainSingle()
            .Which.Should().BeEquivalentTo([DeviceViewers.GroupName(alice), DeviceViewers.GroupName(bob)]);
        clients.DidNotReceive().Group(Arg.Any<string>());
        clients.DidNotReceive().Client(Arg.Any<string>());

        await proxy.ReceivedWithAnyArgs(1).SendCoreAsync(default!, default!, default);
        await proxy.Received(1).SendCoreAsync(
            DeviceUpdatesHub.DeviceStateChangedMethod,
            Arg.Is<object?[]>(args => args.Length == 1 && ReferenceEquals(args[0], payload)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Source_state_change_is_sent_once_to_exactly_the_authorized_users_groups()
    {
        var deviceId = Guid.NewGuid();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();

        var notifier = CreateNotifier(new Dictionary<Guid, DeviceViewers>
        {
            [deviceId] = DeviceViewers.From([alice, bob]),
            [Guid.NewGuid()] = DeviceViewers.From([Guid.NewGuid()]),
        });

        var payload = new DeviceSourceStateChangedEvent(deviceId, Guid.NewGuid(), null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "fresh");
        await notifier.NotifyDeviceSourceStateChangedAsync(payload);

        groupSends.Should().ContainSingle()
            .Which.Should().BeEquivalentTo([DeviceViewers.GroupName(alice), DeviceViewers.GroupName(bob)]);
        await proxy.ReceivedWithAnyArgs(1).SendCoreAsync(default!, default!, default);
        await proxy.Received(1).SendCoreAsync(
            DeviceUpdatesHub.DeviceSourceStateChangedMethod,
            Arg.Is<object?[]>(args => args.Length == 1 && ReferenceEquals(args[0], payload)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Sent_messages_metric_counts_one_per_authorized_user()
    {
        var deviceId = Guid.NewGuid();
        var notifier = CreateNotifier(new Dictionary<Guid, DeviceViewers>
        {
            [deviceId] = DeviceViewers.From([Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()]),
        });

        await notifier.NotifyDeviceStateChangedAsync(
            new DeviceStateChangedEvent(deviceId, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh"));

        meterFactory.Sum("reeve_signalr_messages_sent_total", "filtered", false).Should().Be(3);
    }

    [Fact]
    public async Task Availability_definition_command_and_event_channels_all_route_through_the_user_groups()
    {
        var deviceId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var notifier = CreateNotifier(new Dictionary<Guid, DeviceViewers>
        {
            [deviceId] = DeviceViewers.From([userId]),
        });

        await notifier.NotifyDeviceAvailabilityChangedAsync(
            new DeviceAvailabilityChangedEvent(deviceId, "Online", DateTimeOffset.UtcNow));
        await notifier.NotifyDeviceDefinitionChangedAsync(new DeviceDefinitionChangedEvent(deviceId, "Light", null, []));
        await notifier.NotifyDeviceCommandStatusChangedAsync(
            new DeviceCommandStatusChangedEvent(deviceId, Guid.NewGuid(), "turn_on", "Completed", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
            Guid.NewGuid());
        await notifier.NotifyDeviceEventOccurredAsync(
            new DeviceEventOccurredEvent(deviceId, "button.singleClick", new DeviceEventPayload(ButtonIndex: 0), DateTimeOffset.UtcNow));

        groupSends.Should().HaveCount(4).And.OnlyContain(groups => groups.SequenceEqual(new[] { DeviceViewers.GroupName(userId) }));
        clients.DidNotReceive().Client(Arg.Any<string>());
        await proxy.Received(1).SendCoreAsync(DeviceUpdatesHub.DeviceDefinitionChangedMethod, Arg.Any<object?[]>(), Arg.Any<CancellationToken>());
        await proxy.ReceivedWithAnyArgs(4).SendCoreAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_command_status_names_the_sender_only_to_the_viewers_who_may_see_them()
    {
        var deviceId = Guid.NewGuid();
        var sender = Guid.NewGuid();
        var auditor = Guid.NewGuid();
        var member = Guid.NewGuid();
        var guest = Guid.NewGuid();
        var provider = ViewersProvider(new Dictionary<Guid, DeviceViewers> { [deviceId] = DeviceViewers.From([auditor, member, guest]) });
        provider.SenderNameShownTo(Arg.Any<Guid>(), Arg.Any<Guid?>()).Returns((string?)null);
        provider.SenderNameShownTo(auditor, sender).Returns("Sam");
        var hubContext = Substitute.For<IHubContext<DeviceUpdatesHub>>();
        hubContext.Clients.Returns(clients);
        var notifier = new SignalRDeviceRealtimeNotifier(hubContext, provider, metrics);

        await notifier.NotifyDeviceCommandStatusChangedAsync(
            new DeviceCommandStatusChangedEvent(deviceId, Guid.NewGuid(), "on", "Accepted", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
            sender);

        sent.Select(item => ((DeviceCommandStatusChangedEvent)item.Arguments[0]!).RequestedBy).Should().Equal(
            groupSends.Select(groups => groups.Contains(DeviceViewers.GroupName(auditor)) ? "Sam" : null));
        groupSends.Should().HaveCount(2);
        groupSends.SelectMany(groups => groups).Should().BeEquivalentTo(
            [DeviceViewers.GroupName(auditor), DeviceViewers.GroupName(member), DeviceViewers.GroupName(guest)]);
        meterFactory.Sum("reeve_signalr_messages_sent_total", "filtered", false).Should().Be(3);
    }

    [Fact]
    public async Task A_replica_that_does_not_serve_sends_nothing()
    {
        var notifier = CreateNotifier(new Dictionary<Guid, DeviceViewers>());

        await notifier.NotifyDeviceStateChangedAsync(
            new DeviceStateChangedEvent(Guid.NewGuid(), null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh"));

        groupSends.Should().BeEmpty();
        clients.DidNotReceive().Group(Arg.Any<string>());
        await proxy.DidNotReceiveWithAnyArgs().SendCoreAsync(default!, default!, default);
    }

    [Fact]
    public async Task Model_finding_delta_only_includes_objects_visible_to_each_device_viewer()
    {
        var deviceId = Guid.NewGuid();
        var automationId = Guid.NewGuid();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var visibility = Substitute.For<IDeviceModelFindingVisibility>();
        visibility.CanSeeObjectAsync(alice, "automation", automationId, Arg.Any<CancellationToken>()).Returns(true);
        visibility.CanSeeObjectAsync(bob, "automation", automationId, Arg.Any<CancellationToken>()).Returns(false);
        var hubContext = Substitute.For<IHubContext<DeviceUpdatesHub>>();
        hubContext.Clients.Returns(clients);
        var snapshotProvider = ViewersProvider(new Dictionary<Guid, DeviceViewers> { [deviceId] = DeviceViewers.From([alice, bob]) });
        var notifier = new DeviceModelFindingDeltaNotifier(hubContext, snapshotProvider, visibility, metrics);

        await notifier.NotifyDeviceModelFindingsChangedAsync(new DeviceModelFindingsChangedEvent(deviceId,
            [new DeviceModelFindingObject("automation", automationId)]), CancellationToken.None);

        clients.Received(1).Group(DeviceViewers.GroupName(alice));
        clients.Received(1).Group(DeviceViewers.GroupName(bob));
        var delivered = sent.Select(item => item.Arguments[0]).OfType<DeviceModelFindingsChangedEvent>().ToArray();
        delivered.Should().HaveCount(2);
        delivered.SelectMany(item => item.Objects).Should().ContainSingle().Which.ObjectId.Should().Be(automationId);
    }

    [Fact]
    public void SignalR_singleton_and_scoped_finding_notifier_resolve_with_scope_validation()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IHubContext<DeviceUpdatesHub>>());
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddSingleton(metrics);
        services.AddScoped<IDeviceModelFindingVisibility>(_ => Substitute.For<IDeviceModelFindingVisibility>());
        services.AddSingleton<IDeviceRealtimeNotifier, SignalRDeviceRealtimeNotifier>();
        services.AddScoped<IDeviceModelFindingDeltaNotifier, DeviceModelFindingDeltaNotifier>();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        provider.GetRequiredService<IDeviceRealtimeNotifier>().Should().NotBeNull();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<IDeviceModelFindingDeltaNotifier>().Should().NotBeNull();
    }

    [Fact]
    public async Task A_replica_that_does_not_serve_sends_no_model_finding_delta()
    {
        var deviceId = Guid.NewGuid();
        var visibility = Substitute.For<IDeviceModelFindingVisibility>();
        var hubContext = Substitute.For<IHubContext<DeviceUpdatesHub>>();
        hubContext.Clients.Returns(clients);
        var notifier = new DeviceModelFindingDeltaNotifier(hubContext, ViewersProvider(new Dictionary<Guid, DeviceViewers>()), visibility, metrics);

        await notifier.NotifyDeviceModelFindingsChangedAsync(new DeviceModelFindingsChangedEvent(deviceId,
            [new DeviceModelFindingObject("automation", Guid.NewGuid())]), CancellationToken.None);

        sent.Should().BeEmpty();
        clients.DidNotReceive().Group(Arg.Any<string>());
        await visibility.DidNotReceiveWithAnyArgs().CanSeeObjectAsync(default, default!, default, default);
    }

    [Fact]
    public async Task Device_nobody_may_see_sends_nothing()
    {
        var deviceId = Guid.NewGuid();
        var notifier = CreateNotifier(new Dictionary<Guid, DeviceViewers> { [deviceId] = DeviceViewers.From([]) });

        await notifier.NotifyDeviceStateChangedAsync(
            new DeviceStateChangedEvent(deviceId, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh"));

        groupSends.Should().BeEmpty();
        await proxy.DidNotReceiveWithAnyArgs().SendCoreAsync(default!, default!, default);
        meterFactory.Sum("reeve_signalr_messages_sent_total", "filtered", false).Should().Be(0);
    }

    public void Dispose()
    {
        metrics.Dispose();
        meterFactory.Dispose();
    }
}

internal sealed class RecordingMeterFactory : IMeterFactory
{
    private readonly List<Meter> meters = [];
    private readonly List<(string Name, long Value, KeyValuePair<string, object?>[] Tags)> recorded = [];
    private readonly MeterListener listener = new();

    public RecordingMeterFactory()
    {
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (meters.Contains(instrument.Meter))
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            lock (recorded)
                recorded.Add((instrument.Name, value, tags.ToArray()));
        });
        listener.Start();
    }

    public Meter Create(MeterOptions options)
    {
        var meter = new Meter(options);
        meters.Add(meter);
        listener.RecordObservableInstruments();
        return meter;
    }

    public long Sum(string instrumentName, string tagKey, object tagValue)
    {
        lock (recorded)
            return recorded
                .Where(r => r.Name == instrumentName && r.Tags.Any(t => t.Key == tagKey && Equals(t.Value, tagValue)))
                .Sum(r => r.Value);
    }

    public void Dispose()
    {
        listener.Dispose();
        foreach (var meter in meters)
            meter.Dispose();
    }
}
