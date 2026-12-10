using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Cameras;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public abstract class PooledCameraEndToEndTests(PoolTransport transport) : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string Source = "fixture-1";
    private protected static readonly TimeSpan Guard = PoolHostContainer.Guard;
    private protected static readonly CameraWebRtcSessionOptions NoOptions = new();

    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly List<ProbeFile> probes = [];
    private protected PoolHostContainer container = null!;
    private protected PluginInstanceManager manager = null!;
    private IServiceScope scope = null!;

    private protected CameraWebRtcSessionOpener Opener => scope.ServiceProvider.GetRequiredService<CameraWebRtcSessionOpener>();

    public async ValueTask InitializeAsync()
    {
        var instances = Substitute.For<IPluginInstanceManager>();
        instances.GetPlugin(Arg.Any<Guid>()).Returns(call => manager?.GetPlugin(call.Arg<Guid>()));
        instances.GetLoadedPlugin(Arg.Any<Guid>()).Returns(call => manager?.GetPlugin(call.Arg<Guid>()));
        container = PoolHostContainer.Build(new PoolHostContainerOptions()
        {
            Transport = transport,
            PluginsDirectory = _root,
            Replace = services =>
            {
                services.RemoveAll<IPluginInstanceManager>();
                services.AddSingleton(instances);
                services.RemoveAll<IOptions<CameraMediaPlaneOptions>>();
                services.AddSingleton<IOptions<CameraMediaPlaneOptions>>(Options.Create(new CameraMediaPlaneOptions
                {
                    Enabled = true,
                    ControlAddress = new Uri("http://192.0.2.20:9997/"),
                    SignallingAddress = new Uri("http://192.0.2.20:8889/"),
                    Username = "plane",
                    IngestCandidateGrace = TimeSpan.FromMilliseconds(10),
                }));
            },
        });
        manager = NewManager(pooledTypes: container.Types);
        HostServicesAre(host.Host);
        InstallPoolFixture();
        scope = container.Services.CreateScope();
        await container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await manager.StopAllAsync(CancellationToken.None).GuardedAsync("the manager to stop every instance");
        }
        finally
        {
            scope.Dispose();
            try
            {
                await container.DisposeAsync();
            }
            finally
            {
                foreach (var probe in probes)
                {
                    probe.Dispose();
                }
            }
        }
    }

    [Fact]
    public async Task A_session_opened_through_the_opener_relays_signals_both_ways_in_order()
    {
        var probe = await StartAsync(("webrtc", "open"));
        var viewer = new RecordingSignalSink();

        var opening = await Opener.OpenAsync(_instanceId, "burst", NoOptions, viewer, CancellationToken.None).GuardedAsync("the open");
        await viewer.WaitForAsync(20);
        var session = opening.Session!;
        await session.SendAsync(new CameraSignal(CameraSignalKind.Offer, "offer-1"), CancellationToken.None).AsTask().GuardedAsync("the offer");
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: "from-viewer-1"), CancellationToken.None).AsTask().GuardedAsync("the first candidate");
        await session.SendAsync(new CameraSignal(CameraSignalKind.Candidate, Candidate: "from-viewer-2"), CancellationToken.None).AsTask().GuardedAsync("the second candidate");
        await viewer.WaitForAsync(21);

        viewer.Raised.Where(signal => signal.Kind == CameraSignalKind.Candidate).Select(signal => signal.Candidate)
            .Should().Equal(Enumerable.Range(0, 20).Select(index => $"c{index}"));
        viewer.Raised.Where(signal => signal.Kind == CameraSignalKind.Answer).Should().ContainSingle().Which.Sdp.Should().Be("fixture-answer");
        probe.Lines().Where(line => line.StartsWith("webrtc-signal:burst:", StringComparison.Ordinal)).Should().Equal(
            Reached("burst", CameraSignalKind.Offer, "offer-1", null),
            Reached("burst", CameraSignalKind.Candidate, null, "from-viewer-1"),
            Reached("burst", CameraSignalKind.Candidate, null, "from-viewer-2"));
        await session.DisposeAsync().AsTask().GuardedAsync("the session to close");
        await probe.WaitForLineAsync("webrtc-disposed:burst").GuardedAsync("the session to be closed in the pool");
    }

    [Fact]
    public async Task A_signal_the_plugin_raises_inside_its_open_reaches_the_caller_s_sink()
    {
        _ = await StartAsync(("webrtc", "open"));
        var viewer = new RecordingSignalSink();

        var opening = await Opener.OpenAsync(_instanceId, "inside", NoOptions, viewer, CancellationToken.None).GuardedAsync("the open");
        await viewer.WaitForAsync(1);

        opening.Session.Should().NotBeNull();
        viewer.Raised.Should().Equal(new CameraSignal(CameraSignalKind.Candidate, "sdp-x", "candidate-x", "mid-x", 7, "reason-x", CameraEndReason.IceFailed));
        await opening.Session!.DisposeAsync().AsTask().GuardedAsync("the session to close");
    }

    [Fact]
    public async Task Stopping_and_disposing_the_instance_disposes_its_sessions_in_the_pool_and_then_ends_them_for_the_viewer()
    {
        var probe = await StartAsync(("webrtc", "open"));
        var viewers = new[] { new RecordingSignalSink(), new RecordingSignalSink() };
        for (var index = 0; index < viewers.Length; index++)
        {
            var opening = await Opener.OpenAsync(_instanceId, $"held-{index}", NoOptions, viewers[index], CancellationToken.None).GuardedAsync("the open");
            opening.Session.Should().NotBeNull();
        }

        await manager.StopInstanceWithResultAsync(_instanceId, CancellationToken.None).GuardedAsync("the instance to stop");

        foreach (var viewer in viewers)
        {
            await viewer.WaitForAsync(1);
            viewer.Raised.Should().Equal(new CameraSignal(CameraSignalKind.End, EndReason: CameraEndReason.Unknown));
        }

        await probe.WaitForLineAsync("webrtc-disposed:held-0").GuardedAsync("the first session to be disposed in the pool");
        await probe.WaitForLineAsync("webrtc-disposed:held-1").GuardedAsync("the second session to be disposed in the pool");
    }

    [Fact]
    public async Task A_parked_viewer_sink_does_not_delay_a_device_event_of_the_instance()
    {
        _ = await StartAsync(("webrtc", "open"));
        var park = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewer = new RecordingSignalSink { Park = park };
        var opening = await Opener.OpenAsync(_instanceId, "burst", NoOptions, viewer, CancellationToken.None).GuardedAsync("the open");
        await viewer.WaitForAsync(1);
        var input = manager.GetInputPlugin(_instanceId)!;

        try
        {
            await input.SendDeviceCommandAsync(Source, "echo", "{\"on\":true}", CancellationToken.None).GuardedAsync("the command while the viewer is parked");

            await host.Events.Received(1).DeviceStateChangedAsync(Source, "{\"on\":true}", Arg.Any<CancellationToken>());
            viewer.Raised.Should().HaveCount(1);
        }
        finally
        {
            park.TrySetResult();
        }

        await viewer.WaitForAsync(20);
        await opening.Session!.DisposeAsync().AsTask().GuardedAsync("the session to close");
    }

    [Fact]
    public async Task The_origin_and_the_plane_ingest_of_the_fixture_reach_their_resolvers()
    {
        _ = await StartAsync(("origin", "full"), ("plane-ingest", "pull"));

        var origin = await scope.ServiceProvider.GetRequiredService<CameraMediaOriginResolver>()
            .ResolveAsync(_instanceId, "cam-7", CancellationToken.None).GuardedAsync("the origin");
        var ingest = await scope.ServiceProvider.GetRequiredService<MediaPlaneCameraPaths>()
            .DeclaredAsync(_instanceId, "cam-7", CancellationToken.None).GuardedAsync("the plane ingest");

        origin.Should().NotBeNull();
        origin!.BaseUri.Should().Be(new Uri("http://user:origin-secret@192.0.2.9:1984/base/"));
        origin.SnapshotPath.Should().Be("/snapshot.jpg?src=cam-7");
        origin.MseStreamPath.Should().Be("/stream.mp4");
        origin.Headers.Should().BeEquivalentTo(new Dictionary<string, string> { ["x-token"] = "header-secret", ["accept"] = "image/jpeg" });
        origin.EventSnapshotPathTemplate.Should().Be("/events/{eventId}/snapshot.jpg");
        origin.EventClipPathTemplate.Should().Be("/events/{eventId}/clip.mp4");
        ingest.Declared.Should().NotBeNull();
        ingest.Declared!.Kind.Should().Be(CameraPlaneIngestKind.Pull);
        ingest.Declared.Address.Should().Be(new Uri("rtsp://192.0.2.9:554/live"));
        ingest.Declared.Username.Should().Be("viewer");
        ingest.Declared.Password.Should().Be("fixture-secret");
    }

    [Fact]
    public async Task The_ingest_negotiator_gets_its_answer_from_a_pooled_plugin()
    {
        _ = await StartAsync(("webrtc", "open"), ("webrtc-can", "true"));

        var negotiates = await Opener.CanNegotiateAsync(_instanceId, "plain", CancellationToken.None).GuardedAsync("the can-negotiate answer");
        var negotiation = await scope.ServiceProvider.GetRequiredService<MediaPlaneIngestNegotiator>()
            .NegotiateAsync(_instanceId, "plain", "v=0\r\n", CancellationToken.None).GuardedAsync("the negotiation");

        negotiates.Should().BeTrue();
        negotiation.Session.Should().NotBeNull();
        negotiation.AnswerSdp.Should().Contain("fixture-answer");
        await negotiation.Session!.DisposeAsync().AsTask().GuardedAsync("the session to close");
    }

    private static string Reached(string source, CameraSignalKind kind, string? sdp, string? candidate) =>
        $"webrtc-signal:{source}:{kind}|{sdp}|{candidate}||||Unknown|";

    private protected async Task<ProbeFile> StartAsync(params (string Key, string Value)[] config)
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        var replica = await container.ReplicaAsync().GuardedAsync("the pool replica");
        SetConfig([("probe", probe.Path), .. config]);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).GuardedAsync("the instance to start"));
        await probe.WaitForLineAsync($"started {replica.ProcessId}").GuardedAsync("the plugin to start in the pool");
        return probe;
    }
}

public sealed class PooledCameraEndToEndTestsOverPipes() : PooledCameraEndToEndTests(PoolTransport.Pipes)
{
    [Fact]
    public async Task Killing_the_pool_ends_every_open_session_with_an_end_signal_and_a_new_session_opens_after_the_relaunch()
    {
        _ = await StartAsync(("webrtc", "open"));
        var first = await container.ReplicaAsync();
        var viewers = new[] { new RecordingSignalSink(), new RecordingSignalSink() };
        var openings = new List<CameraWebRtcOpening>();
        foreach (var (viewer, index) in viewers.Select((viewer, index) => (viewer, index)))
        {
            var opening = await Opener.OpenAsync(_instanceId, $"plain-{index}", NoOptions, viewer, CancellationToken.None).GuardedAsync("the open");
            opening.Session.Should().NotBeNull();
            openings.Add(opening);
        }

        var restarted = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observingManager = Substitute.For<IPluginInstanceManager>();
        observingManager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var result = await manager.RestartInstanceWithResultAsync(call.Arg<Guid>(), call.Arg<CancellationToken>());
                restarted.TrySetResult(result);
                return result;
            });
        var observed = new ObservedReplicas(container.PoolDirectory);
        await container.NewLossRecovery(observingManager, observed).StartAsync(CancellationToken.None);
        await observed.FirstServedAsync(Guard).GuardedAsync("the recovery to hold the first pool");

        container.Launcher.KillAll();

        foreach (var viewer in viewers)
        {
            await viewer.WaitForAsync(1);
            viewer.Raised.Should().Equal(new CameraSignal(CameraSignalKind.End, EndReason: CameraEndReason.Unknown));
        }

        foreach (var opening in openings)
        {
            await opening.Session!.DisposeAsync().AsTask().GuardedAsync("the session of the lost pool to be disposed");
        }

        RequireOk(await restarted.Task.GuardedAsync("the instance to restart in the relaunched pool"));
        var second = await container.ReplicaAsync();
        second.ProcessId.Should().NotBe(first.ProcessId);
        var again = new RecordingSignalSink();
        var reopened = await Opener.OpenAsync(_instanceId, "plain-again", NoOptions, again, CancellationToken.None).GuardedAsync("the open after the relaunch");
        await reopened.Session!.SendAsync(new CameraSignal(CameraSignalKind.Offer, "offer-2"), CancellationToken.None).AsTask().GuardedAsync("the offer after the relaunch");
        await again.WaitForAsync(1);

        again.Raised.Should().Equal(new CameraSignal(CameraSignalKind.Answer, "fixture-answer"));
        await reopened.Session.DisposeAsync().AsTask().GuardedAsync("the session to close");
    }
}

public sealed class PooledCameraEndToEndTestsOverWebSocket() : PooledCameraEndToEndTests(PoolTransport.WebSocket)
{
    [Fact]
    public async Task The_camera_plugin_started_through_the_manager_runs_in_the_connecting_process()
    {
        _ = await StartAsync();

        var replica = await container.ReplicaAsync().GuardedAsync("the connecting pool replica");
        replica.PoolId.Should().Be(PoolHostContainer.ConnectingPoolId);
        replica.ProcessId.Should().Be(container.ConnectedProcess!.ProcessId);
    }
}
