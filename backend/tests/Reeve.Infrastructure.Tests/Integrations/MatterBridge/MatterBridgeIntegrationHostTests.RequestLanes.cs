using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Application.Cameras;
using Reeve.Application.Integrations;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Plugins;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.PluginAbstractions.Devices;
using Reeve.Tests.Shared;
using Xunit;
using Spin = Reeve.Infrastructure.Tests.Plugins.Spin;
using ISceneService = Reeve.Application.Scenes.ISceneService;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed partial class MatterBridgeIntegrationHostTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(1)]
    [InlineData(40)]
    public async Task A_command_to_another_device_is_served_while_devices_that_do_not_answer_hold_theirs(int silent)
    {
        var devices = new HeldDevices();
        var link = LinkTo(devices);
        for (var i = 0; i < silent; i++)
        {
            await SendCommandAsync(link, $"silent-{i}", devices.Silent());
        }

        var answering = Guid.NewGuid();
        await SendCommandAsync(link, "answering", answering);

        await devices.AnsweredAsync(answering).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_scene_a_picture_a_ticket_and_the_pairing_messages_are_served_while_a_device_does_not_answer()
    {
        var devices = new HeldDevices();
        var sceneId = Guid.NewGuid();
        var link = LinkTo(devices, scopeFactory: RequestScopeFactory(), exposedScene: sceneId);
        var answers = new RequestAnswers(link);
        await SendCommandAsync(link, "silent", devices.Silent());

        await link.IngestDataAsync(MatterBridgeSessionFrames.CreateSceneActivateData(
            new MatterBridgeSceneActivate("scene", sceneId.ToString(), 1))).AsTask().WaitAsync(HangGuard);
        await link.IngestDataAsync(MatterBridgeSessionFrames.CreateSnapshotRequestData(
            new MatterBridgeSnapshotRequest("picture", Guid.NewGuid().ToString(), 1))).AsTask().WaitAsync(HangGuard);
        await link.IngestDataAsync(SessionProtocol.CreateData(
            new MatterBridgeMediaTicketRequest("ticket", Guid.NewGuid().ToString(), 1), MatterBridgeDataKinds.MediaTicketRequest))
            .AsTask().WaitAsync(HangGuard);
        await link.IngestDataAsync(MatterBridgeSessionFrames.CreateCommissioningStateData(
            new MatterBridgeCommissioningState(false, true, 0xFFF1, 0x8001, QrCodePayload: "MT:OPEN"))).AsTask().WaitAsync(HangGuard);
        await link.IngestDataAsync(MatterBridgeSessionFrames.CreateFabricListData(
            new MatterBridgeFabricList([new MatterBridgeFabricDescriptor(4, 0x1234, "4", null)]))).AsTask().WaitAsync(HangGuard);

        await answers.ToAsync("scene").WaitAsync(HangGuard);
        await answers.ToAsync("picture").WaitAsync(HangGuard);
        await answers.ToAsync("ticket").WaitAsync(HangGuard);
        await Spin.UntilAsync(
            () => link.LastCommissioningState?.QrCodePayload == "MT:OPEN" && link.LastFabricList?.Fabrics.Count == 1, HangGuard);
    }

    [Fact]
    public async Task Commands_to_one_device_run_one_after_another_in_the_order_they_came()
    {
        var devices = new HeldDevices();
        var link = LinkTo(devices);
        var device = devices.Silent();
        await SendCommandAsync(link, "on", device, isOn: true);
        await SendCommandAsync(link, "off", device, isOn: false);
        var other = Guid.NewGuid();
        await SendCommandAsync(link, "other", other);
        await devices.AnsweredAsync(other).WaitAsync(HangGuard);
        devices.StartedFor(device).Should().Equal(true);

        devices.Release(device);

        await devices.AnsweredAsync(device, times: 2).WaitAsync(HangGuard);
        devices.StartedFor(device).Should().Equal(true, false);
    }

    private static MatterBridgeIntegrationHost.RunningLink LinkTo(
        HeldDevices devices, TimeProvider? time = null, IServiceScopeFactory? scopeFactory = null, Guid? exposedScene = null)
    {
        var scenes = Substitute.For<ISceneControlAccess>();
        ConfigureSceneList(scenes, exposedScene is { } listed ? [new SceneSummary(listed, "Movie Night")] : []);
        var states = new EmptyLiveStateReader();
        if (exposedScene is { } exposed) states.ExposedScenes.Add(exposed);
        return BuildLink(Substitute.For<IDeviceReadAccess>(), devices.Control, scenes, exposeCoordinators: false,
            cameraScopeFactory: scopeFactory, time: time, liveStateReader: states);
    }

    private static Task SendCommandAsync(
        MatterBridgeIntegrationHost.RunningLink link, string correlationId, Guid device, bool isOn = true) =>
        link.IngestDataAsync(MatterBridgeSessionFrames.CreateCanonicalCommandData(
            new MatterBridgeCanonicalCommand(correlationId, device.ToString(), 1, new CanonicalDeviceCommandRequest(
                DeviceType.Light, [new DeviceCommandValue("light.isOn", CapabilityKind.Toggle, BoolValue: isOn)]))))
            .AsTask().WaitAsync(HangGuard);

    private static IServiceScopeFactory RequestScopeFactory(ISceneService? scenes = null, ICameraMediaAccess? cameras = null)
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(ISceneService)).Returns(scenes ?? Substitute.For<ISceneService>());
        provider.GetService(typeof(ICameraMediaAccess)).Returns(cameras ?? Substitute.For<ICameraMediaAccess>());
        provider.GetService(typeof(ICameraMediaOriginResolver)).Returns(Substitute.For<ICameraMediaOriginResolver>());
        provider.GetService(typeof(IMatterBridgeMediaTicketService)).Returns(Substitute.For<IMatterBridgeMediaTicketService>());
        provider.GetService(typeof(IIntegrationSettingsStore)).Returns(Substitute.For<IIntegrationSettingsStore>());
        provider.GetService(typeof(CameraProxyClient)).Returns(
            new CameraProxyClient(new HttpClient(new StubJpegHandler([1])),
                NullLogger<CameraProxyClient>.Instance));
        provider.GetService(typeof(IOptions<CameraMediaOptions>)).Returns(Options.Create(new CameraMediaOptions()));
        provider.GetService(typeof(DeviceIngestViewCache)).Returns(
            IngestViewCaching.Standalone(new TestClock(DateTimeOffset.UnixEpoch)));
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);
        return scopeFactory;
    }

    private sealed class RequestAnswers
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<object>> answers = new();

        public RequestAnswers(MatterBridgeIntegrationHost.RunningLink link) =>
            link.SetPublishObserverForTest((_, payload) =>
            {
                var correlationId = payload switch
                {
                    MatterBridgeCommandResponse command => command.CorrelationId,
                    MatterBridgeSnapshotResponse picture => picture.CorrelationId,
                    MatterBridgeMediaTicketResponse ticket => ticket.CorrelationId,
                    _ => null,
                };
                if (correlationId is not null) Slot(correlationId).TrySetResult(payload!);
            });

        public Task<object> ToAsync(string correlationId) => Slot(correlationId).Task;

        public async Task<MatterBridgeCommandResponse> CommandAsync(string correlationId) =>
            (MatterBridgeCommandResponse)await ToAsync(correlationId).WaitAsync(HangGuard);

        private TaskCompletionSource<object> Slot(string correlationId) =>
            answers.GetOrAdd(correlationId, _ => new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    private sealed class HeldDevices
    {
        private readonly Lock gate = new();
        private readonly Dictionary<Guid, TaskCompletionSource> held = [];
        private readonly List<(Guid Device, bool IsOn)> started = [];
        private readonly List<Guid> answered = [];
        private readonly List<(Func<bool> Reached, TaskCompletionSource Signal)> waiters = [];

        public HeldDevices()
        {
            Control = Substitute.For<IDeviceControlAccess>();
            Control.SendCanonicalCommandForUserAsync(
                    BridgeIdentityId, Arg.Any<Guid>(), Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
                .Returns(call => RunAsync(
                    call.ArgAt<Guid>(1), call.ArgAt<CanonicalDeviceCommandRequest>(2).Values.Single().BoolValue == true,
                    call.ArgAt<CancellationToken>(3)));
        }

        public IDeviceControlAccess Control { get; }

        public Guid Silent()
        {
            var device = Guid.NewGuid();
            lock (gate) held[device] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return device;
        }

        public void Release(Guid device)
        {
            lock (gate) held[device].TrySetResult();
        }

        public IReadOnlyList<bool> StartedFor(Guid device)
        {
            lock (gate) return started.Where(call => call.Device == device).Select(call => call.IsOn).ToList();
        }

        public Task StartedAsync(Guid device, int times = 1) =>
            WhenAsync(() => started.Count(call => call.Device == device) >= times);

        public Task AnsweredAsync(Guid device, int times = 1) =>
            WhenAsync(() => answered.Count(done => done == device) >= times);

        private async Task<DeviceCommandResult> RunAsync(Guid device, bool isOn, CancellationToken cancellationToken)
        {
            Task? hold;
            lock (gate)
            {
                started.Add((device, isOn));
                hold = held.GetValueOrDefault(device)?.Task;
                Signal();
            }

            if (hold is not null) await hold.WaitAsync(cancellationToken);
            lock (gate)
            {
                answered.Add(device);
                Signal();
            }

            return MatterBridgeFacadeRecords.Accepted(device);
        }

        private Task WhenAsync(Func<bool> reached)
        {
            lock (gate)
            {
                if (reached()) return Task.CompletedTask;
                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Add((reached, signal));
                return signal.Task;
            }
        }

        private void Signal()
        {
            foreach (var (_, signal) in waiters.Where(waiter => waiter.Reached())) signal.TrySetResult();
        }
    }
}
