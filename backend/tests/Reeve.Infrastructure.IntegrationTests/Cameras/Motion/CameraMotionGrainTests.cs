using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Cameras.Motion;

[Collection("InfrastructureIntegration")]
public sealed class CameraMotionGrainTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly EdgeRecorder edges = new();
    private readonly Guid camera = Guid.NewGuid();

    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync() =>
        cluster = await BackendTestCluster.StartAsync(2, new SiloSetup(
            (services, _) =>
            {
                services.AddSingleton<IMotionEdgePublisher>(edges);
                services.AddBackendSiloService<IMotionEdgePublisher>();
            },
            BackendSilo.GrainAssemblies));

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task Heartbeats_that_arrive_on_two_replicas_give_one_stretch_that_is_read_on_both_and_closed_by_itself()
    {
        foreach (var silo in cluster.Silos)
        {
            await BeatAsync(silo);
        }

        var started = await edges.NextAsync();
        foreach (var silo in cluster.Silos)
        {
            (await new CameraMotionReader(silo.Main.GetRequiredService<IBackendCluster>()).ReadCountedAsync([camera], CancellationToken.None))
                .Should().Equal(camera);
        }

        var stopped = await edges.NextAsync();

        started.Edge.Started.Should().BeTrue();
        stopped.Edge.Should().Match<MotionEdge>(edge => !edge.Started && edge.StretchId == started.Edge.StretchId);
        (started.Camera, stopped.Camera).Should().Be((camera, camera));
    }

    [Fact]
    public async Task A_stretch_that_is_open_when_its_replica_stops_is_closed_before_the_replica_is_gone()
    {
        await BeatAsync(cluster.Silos[0]);
        var started = await edges.NextAsync();

        foreach (var silo in cluster.Silos)
        {
            await cluster.StopGracefullyAsync(silo);
        }

        edges.TryNext(out var stopped).Should().BeTrue();
        stopped.Edge.Should().Match<MotionEdge>(edge => !edge.Started && edge.StretchId == started.Edge.StretchId);
    }

    private Task BeatAsync(ClusterSilo silo) =>
        new CameraMotionGate(silo.Main.GetRequiredService<IBackendCluster>(), NullLogger<CameraMotionGate>.Instance)
            .OnHeartbeatAsync(camera, DeviceTypes.Camera, observedAtUtc: null, CancellationToken.None);

    private sealed class EdgeRecorder : IMotionEdgePublisher
    {
        private readonly Channel<(Guid Camera, MotionEdge Edge)> published = Channel.CreateUnbounded<(Guid, MotionEdge)>();

        public Task PublishAsync(Guid cameraId, MotionEdge edge, CancellationToken cancellationToken) =>
            published.Writer.WriteAsync((cameraId, edge), cancellationToken).AsTask();

        public async Task<(Guid Camera, MotionEdge Edge)> NextAsync() =>
            await published.Reader.ReadAsync().AsTask().WaitAsync(Generous);

        public bool TryNext(out (Guid Camera, MotionEdge Edge) next) => published.Reader.TryRead(out next);
    }
}
