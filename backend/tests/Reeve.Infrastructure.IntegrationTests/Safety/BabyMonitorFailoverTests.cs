using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Orleans.Runtime;
using Reeve.Application.BabyMonitor;
using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Safety;

[Collection("InfrastructureIntegration")]
public sealed class BabyMonitorFailoverTests : IAsyncLifetime, IBabyMonitorMessageSender, IBabyMonitorProfileSource
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly Channel<BabyMonitorMessage> sent = Channel.CreateUnbounded<BabyMonitorMessage>();
    private readonly Guid camera = Guid.NewGuid();
    private readonly Guid user = Guid.NewGuid();
    private readonly BabyMonitorProfileSnapshot profile;

    private BackendTestCluster cluster = null!;

    public BabyMonitorFailoverTests()
    {
        var rules = new BabyMonitorRules(
            Guid.NewGuid(), 1, camera, new HashSet<string> { "crying" }, 1, TimeSpan.Zero, 0.5, false, TimeSpan.Zero, TimeSpan.FromMinutes(5), null);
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
    public async Task An_acknowledged_alarm_stays_acknowledged_when_the_replica_that_watched_the_room_dies()
    {
        var room = Room(cluster.Silos[0]);
        var session = (await room.StartSessionAsync(user, "phone")).SessionId;
        await room.OnSoundAsync(camera, "crying", 0.9);
        var episode = (await NextAsync(BabyMonitorMessageKinds.Alert)).EpisodeId!.Value;
        (await room.AcknowledgeAsync(episode, user)).Should().BeTrue();
        await NextAsync(BabyMonitorMessageKinds.Acknowledged);
        await StoredAsync(version: 2);

        var survivor = await KillTheRoomsReplicaAsync();

        (await AnswerOfAsync(() => survivor.HeartbeatAsync(session, user))).Should().BeNull("the session died with the replica");
        var restored = (await survivor.StartSessionAsync(user, "phone")).State!.Episode!;
        (restored.Id, restored.AcknowledgedBy).Should().Be((episode, user));
        await survivor.OnSoundAsync(camera, "crying", 0.9);
        var after = (await survivor.GetStateAsync()).Episode!;
        (after.Id, after.RingCount, after.AcknowledgedBy).Should().Be((episode, 1, user));
        after.LastActivityAt.Should().BeAfter(restored.LastActivityAt);
        sent.Reader.TryRead(out _).Should().BeFalse("no second alarm goes out for the same episode");
    }

    [Fact]
    public async Task An_alarm_nobody_acknowledged_is_still_open_when_the_replica_that_watched_the_room_dies()
    {
        var room = Room(cluster.Silos[0]);
        await room.StartSessionAsync(user, "phone");
        await room.OnSoundAsync(camera, "crying", 0.9);
        var episode = (await NextAsync(BabyMonitorMessageKinds.Alert)).EpisodeId;
        await StoredAsync(version: 1);

        var survivor = await KillTheRoomsReplicaAsync();

        var restored = (await AnswerOfAsync(survivor.GetStateAsync)).Episode!;
        ((Guid?)restored.Id, restored.AcknowledgedBy).Should().Be((episode, null));
    }

    [Fact]
    public async Task A_sound_rings_the_phone_while_the_database_answers_nobody()
    {
        var room = Room(cluster.Silos[0]);
        await room.StartSessionAsync(user, "phone");

        await using (var connection = new NpgsqlConnection(cluster.StoreConnectionString))
        {
            await connection.OpenAsync();
            await using var stalled = await connection.BeginTransactionAsync();
            await using (var command = new NpgsqlCommand(
                "LOCK TABLE orleansstorage, orleansmembershiptable, orleansmembershipversiontable, orleansreminderstable IN ACCESS EXCLUSIVE MODE", connection, stalled))
            {
                await command.ExecuteNonQueryAsync();
            }

            await room.OnSoundAsync(camera, "crying", 0.9).WaitAsync(Generous);

            (await NextAsync(BabyMonitorMessageKinds.Alert)).ProfileName.Should().Be("Nursery");
            (await room.GetStateAsync().WaitAsync(Generous)).Episode.Should().NotBeNull();
        }

        await StoredAsync(version: 1);
    }

    public Task SendAsync(Guid userId, BabyMonitorMessage message, CancellationToken cancellationToken)
    {
        sent.Writer.TryWrite(message);
        return Task.CompletedTask;
    }

    Task<BabyMonitorHousehold> IBabyMonitorProfileSource.LoadAsync(CancellationToken ct) => throw new NotSupportedException();

    Task<BabyMonitorProfileSnapshot?> IBabyMonitorProfileSource.LoadAsync(Guid profileId, CancellationToken ct) =>
        Task.FromResult<BabyMonitorProfileSnapshot?>(profile);

    private IBabyMonitorProfileGrain Room(ClusterSilo silo) =>
        silo.Main.GetRequiredService<IBackendCluster>().Grains.GetGrain<IBabyMonitorProfileGrain>(profile.Id);

    private async Task<BabyMonitorMessage> NextAsync(string kind)
    {
        var message = await sent.Reader.ReadAsync().AsTask().WaitAsync(Generous);
        message.Kind.Should().Be(kind);
        return message;
    }

    private async Task<IBabyMonitorProfileGrain> KillTheRoomsReplicaAsync()
    {
        var host = await cluster.Silos[0].Grains.GetGrain<IManagementGrain>(0).GetActivationAddress(Room(cluster.Silos[0]));
        await cluster.StopUngracefullyAsync(cluster.Silos.Single(silo => silo.Address.Equals(host)));
        return Room(cluster.Silos.Single());
    }

    private static async Task<T> AnswerOfAsync<T>(Func<Task<T>> ask)
    {
        T answer = default!;
        await Spin.UntilAsync(
            async () =>
            {
                try
                {
                    answer = await ask();
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            },
            Generous,
            "the room did not answer on the remaining replica");
        return answer;
    }

    private Task StoredAsync(int version) => Spin.UntilAsync(
        async () =>
        {
            await using var connection = new NpgsqlConnection(cluster.StoreConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT coalesce(max(version), 0) FROM orleansstorage", connection);
            return Convert.ToInt32(await command.ExecuteScalarAsync()) >= version;
        },
        Generous,
        "the alarm was not stored");
}
