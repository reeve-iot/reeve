using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.BabyMonitor;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;

namespace Reeve.Infrastructure.IntegrationTests.BabyMonitor;

[Collection("InfrastructureIntegration")]
public sealed class BabyMonitorProfileGrainTests : IAsyncLifetime, IBabyMonitorMessageSender, IBabyMonitorProfileSource
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly ConcurrentQueue<BabyMonitorMessage> sent = new();
    private readonly TaskCompletionSource<BabyMonitorMessage> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Guid camera = Guid.NewGuid();
    private readonly Guid user = Guid.NewGuid();
    private readonly BabyMonitorProfileSnapshot profile;

    private volatile bool deleted;
    private BackendTestCluster cluster = null!;

    public BabyMonitorProfileGrainTests()
    {
        var rules = new BabyMonitorRules(
            Guid.NewGuid(), 1, camera, new HashSet<string> { "crying" }, 1, TimeSpan.Zero, 0.5, false, TimeSpan.Zero, TimeSpan.FromMinutes(2), null);
        profile = new BabyMonitorProfileSnapshot(rules.ProfileId, "Nursery", camera, new Dictionary<Guid, string> { [user] = "Alex" }, rules);
    }

    public async ValueTask InitializeAsync() =>
        cluster = await BackendTestCluster.StartAsync(2, new SiloSetup(
            (services, _) =>
            {
                var cameras = Substitute.For<IBabyMonitorCameraReader>();
                cameras.ReadAsync(camera, Arg.Any<CancellationToken>()).Returns(new BabyMonitorCameraReading(true, false, null));
                services.AddSingleton(new BabyMonitorRooms(
                    this, cameras, Substitute.For<ICameraMotionReader>(), Substitute.For<IBabyMonitorPictureProbe>(), this,
                    Options.Create(new BabyMonitorOptions { Enabled = true }), TimeProvider.System, TimeProvider.System.GetUtcNow(),
                    NullLogger<BabyMonitorRoom>.Instance));
                services.AddBackendSiloService<BabyMonitorRooms>();
            },
            BackendSilo.GrainAssemblies));

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task An_acknowledged_alarm_is_the_same_on_both_replicas_and_survives_the_loss_of_the_room()
    {
        var (first, second) = (Room(cluster.Silos[0]), Room(cluster.Silos[1]));
        (await first.StartSessionAsync(user, "phone")).Outcome.Should().Be(BabyMonitorSessionStartOutcome.Started);
        await second.OnSoundAsync(camera, "crying", 0.9);
        var episode = (await first.GetStateAsync()).Episode!.Id;
        (await second.AcknowledgeAsync(episode, user)).Should().BeTrue();
        (await first.GetStateAsync()).Episode!.AcknowledgedBy.Should().Be(user);

        await cluster.StopGracefullyAsync(cluster.Silos[0]);
        await cluster.StopGracefullyAsync(cluster.Silos[0]);
        var restarted = Room(await cluster.AddSiloAsync());

        var restored = (await restarted.StartSessionAsync(user, "phone")).State!.Episode!;
        restored.Id.Should().Be(episode);
        restored.AcknowledgedBy.Should().Be(user);
        sent.Count(message => message.Kind == BabyMonitorMessageKinds.Alert).Should().Be(1);
    }

    [Fact]
    public async Task A_deleted_profile_ends_its_running_alarm_and_leaves_nothing_behind()
    {
        var room = Room(cluster.Silos[0]);
        await room.StartSessionAsync(user, "phone");
        await room.OnSoundAsync(camera, "crying", 0.9);

        deleted = true;
        await room.ProfileChangedAsync();

        (await ended.Task.WaitAsync(Generous)).Reason.Should().Be(BabyMonitorReasons.ProfileChanged);
        (await room.StartSessionAsync(user, "phone")).Outcome.Should().Be(BabyMonitorSessionStartOutcome.NoProfile);
        (await room.GetStateAsync()).Episode.Should().BeNull();
    }

    public Task SendAsync(Guid userId, BabyMonitorMessage message, CancellationToken cancellationToken)
    {
        sent.Enqueue(message);
        if (message.Kind == BabyMonitorMessageKinds.Ended)
        {
            ended.TrySetResult(message);
        }

        return Task.CompletedTask;
    }

    Task<BabyMonitorHousehold> IBabyMonitorProfileSource.LoadAsync(CancellationToken ct) => throw new NotSupportedException();

    Task<BabyMonitorProfileSnapshot?> IBabyMonitorProfileSource.LoadAsync(Guid profileId, CancellationToken ct) => Task.FromResult(deleted ? null : profile);

    private IBabyMonitorProfileGrain Room(ClusterSilo silo) =>
        silo.Main.GetRequiredService<IBackendCluster>().Grains.GetGrain<IBabyMonitorProfileGrain>(profile.Id);
}
