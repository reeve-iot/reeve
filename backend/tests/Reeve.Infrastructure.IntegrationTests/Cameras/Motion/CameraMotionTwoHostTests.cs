using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Cameras.Motion;

[Collection("InfrastructureIntegration")]
public sealed class CameraMotionTwoHostTests(RedisContainerFixture redisFixture) : IAsyncLifetime
{
    private const int Database = 12;

    private static readonly DateTimeOffset Start = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly Guid camera = Guid.NewGuid();
    private readonly Guid startedTrigger = Guid.NewGuid();
    private readonly Guid stoppedTrigger = Guid.NewGuid();
    private readonly ConcurrentQueue<Fire> fires = new();
    private readonly List<Host> hosts = [];
    private readonly List<IConnectionMultiplexer> connections = [];
    private ReeveDbContext seedContext = null!;
    private string connectionString = null!;

    private IDatabase Db => connections[0].GetDatabase();

    public async ValueTask InitializeAsync()
    {
        connections.Add(await redisFixture.ConnectAsync(Database));
        await Db.KeyDeleteAsync(MotionKeys.Due);

        seedContext = await TestDbContextFactory.CreateAsync();
        connectionString = seedContext.Database.GetConnectionString()!;
        LogicalDeviceTestBuilder.AddLogicalDevice(
            seedContext, camera, "cam-1", "Camera", DeviceTypes.Camera, null, DeviceAvailability.Online, Start, Guid.NewGuid());
        await seedContext.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in hosts)
        {
            await host.StopAsync();
        }

        await Db.KeyDeleteAsync(MotionKeys.Due);
        await Db.KeyDeleteAsync(MotionKeys.Run(camera));
        foreach (var connection in connections)
        {
            connection.Dispose();
        }

        await seedContext.DisposeAsync();
    }

    private sealed record Fire(string Host, string Edge, string Stretch);

    private sealed record Delivered(string Type, string Stretch);

    private sealed class RecordingFires(string host, ConcurrentQueue<Fire> fires) : IAutomationFires
    {
        public void Enqueue(AutomationFire fire) =>
            fires.Enqueue(new Fire(host, (string)fire.Payload!["edge"]!, (string)fire.Payload["stretchId"]!));

        public Task<AutomationFireResult> FireAsync(AutomationFire fire, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FixedAutomations(AutomationState state) : IConfigView<AutomationState>
    {
        public AutomationState? TryGet() => state;
    }

    private sealed class Host
    {
        private readonly CancellationTokenSource stopping = new();
        private ServiceProvider provider = null!;
        private TriggerFeedSubscriber subscriber = null!;
        private MotionStretchCloser closer = null!;
        private MotionStretchProbe probe = null!;
        private bool stopped;

        public required string Name { get; init; }

        public required SignalingTime Time { get; init; }

        public required ConcurrentQueue<Delivered> Seen { get; init; }

        public ICameraMotionGate Gate { get; private set; } = null!;

        public static async Task<Host> StartAsync(
            string name, IConnectionMultiplexer redis, string connectionString, Guid camera, Guid[] triggerIds, string[] edges, ConcurrentQueue<Fire> fires)
        {
            var host = new Host { Name = name, Time = new SignalingTime(Start), Seen = new ConcurrentQueue<Delivered>() };
            await host.WireAsync(redis, connectionString, camera, triggerIds, edges, fires);
            return host;
        }

        private async Task WireAsync(
            IConnectionMultiplexer redis, string connectionString, Guid camera, Guid[] triggerIds, string[] edges, ConcurrentQueue<Fire> fires)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).Options));
            services.AddSingleton<IDeviceRealtimeNotifier, NoOpDeviceRealtimeNotifier>();
            provider = services.BuildServiceProvider();

            var feed = new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance);
            feed.Subscribe((snapshot, _) =>
            {
                Seen.Enqueue(new Delivered(snapshot.EventType, snapshot.Payload.EventId!));
                return Task.CompletedTask;
            });

            var automation = Guid.NewGuid();
            subscriber = new TriggerFeedSubscriber(
                new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance), feed,
                new AutomationTriggerIndexes(
                    new FixedAutomations(AutomationState.Build(
                        [new AutomationRow(automation, true, Guid.NewGuid(), null, false, Guid.NewGuid())],
                        [.. triggerIds.Zip(edges, (id, edge) => new TriggerRow(
                            id, automation, BuiltInTriggerTypes.CameraMotion, $$"""{"deviceId":"{{camera}}","edge":"{{edge}}"}""", true))])),
                    NullLogger<AutomationTriggerIndex>.Instance),
                new RecordingFires(Name, fires), new TestClock(Start), Options.Create(new AutomationFreshnessOptions()),
                Options.Create(new TelemetryIngestOptions()), NullLogger<TriggerFeedSubscriber>.Instance);
            await subscriber.StartAsync(CancellationToken.None);

            var lifetime = Substitute.For<IHostApplicationLifetime>();
            lifetime.ApplicationStopping.Returns(stopping.Token);
            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            var ledger = new RedisMotionStretchLedger(redis);
            var edgePublisher = new MotionEdgePublisher(new DeviceEventEdgePublisher(feed, scopes, NullLogger.Instance, Name));
            closer = new MotionStretchCloser(
                ledger, new DatabaseMotionCameraCheck(scopes), edgePublisher, Time, lifetime, NullLogger<MotionStretchCloser>.Instance);
            var opener = new MotionStretchOpener(ledger, closer, edgePublisher, Time, NullLogger<MotionStretchOpener>.Instance);
            Gate = new CameraMotionGate(new RedisMotionStretchStore(redis), opener, Time, lifetime, NullLogger<CameraMotionGate>.Instance);

            var timersBefore = Time.TimersCreated;
            probe = new MotionStretchProbe(closer, Time, NullLogger<MotionStretchProbe>.Instance);
            await probe.StartAsync(CancellationToken.None);
            await Eventually(() => Task.FromResult(Time.TimersCreated > timersBefore), "the probe's timer exists");
        }

        public bool IsStopped => stopped;

        public Task BeatAsync(Guid camera) => Gate.OnHeartbeatAsync(camera, DeviceTypes.Camera, observedAtUtc: null, CancellationToken.None);

        public async Task StopAsync()
        {
            if (stopped)
            {
                return;
            }

            stopped = true;
            await stopping.CancelAsync();
            await probe.StopAsync(CancellationToken.None);
            await subscriber.StopAsync(CancellationToken.None);
            closer.Dispose();
            await provider.DisposeAsync();
        }
    }

    private async Task<Host> NewHost(string name)
    {
        var connection = await redisFixture.ConnectAsync(Database);
        connections.Add(connection);
        var host = await Host.StartAsync(
            name, connection, connectionString, camera, [startedTrigger, stoppedTrigger], [CameraMotionEdge.Started, CameraMotionEdge.Stopped], fires);
        hosts.Add(host);
        return host;
    }

    private void Advance(TimeSpan by)
    {
        foreach (var host in hosts.Where(host => !host.IsStopped))
        {
            host.Time.Advance(by);
        }
    }

    private Task LetGateKeyLapse() => Db.KeyDeleteAsync(MotionKeys.Run(camera));

    private async Task<IReadOnlyList<(string? EventId, DateTimeOffset OccurredAt)>> HistoryOf(string eventType)
    {
        await using var context = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).Options);
        var rows = await context.DeviceEventLogs.AsNoTracking()
            .Where(row => row.LogicalDeviceId == camera && row.EventType == eventType)
            .Select(row => new { row.EventId, row.OccurredAtUtc })
            .ToListAsync();
        return [.. rows.Select(row => (row.EventId, row.OccurredAtUtc))];
    }

    private static async Task Eventually(Func<Task<bool>> condition, string because)
    {
        for (var attempt = 0; attempt < 1500 && !await condition(); attempt++)
        {
            await Task.Delay(20);
        }

        (await condition()).Should().BeTrue(because);
    }

    private static Task Settle() => Task.Delay(150);

    private IEnumerable<Fire> FiresOf(string edge) => fires.Where(fire => fire.Edge == edge);

    private static int Count(IEnumerable<Host> of, string type) =>
        of.Sum(host => host.Seen.Count(edge => edge.Type == type));

    [Fact]
    public async Task Heartbeats_for_one_camera_at_two_hosts_give_one_start_one_stop_one_row_each_and_one_fire_each()
    {
        var a = await NewHost("A");
        var b = await NewHost("B");

        await a.BeatAsync(camera);
        Advance(TimeSpan.FromSeconds(2));
        await b.BeatAsync(camera);
        Advance(TimeSpan.FromSeconds(2));
        await a.BeatAsync(camera);
        Advance(TimeSpan.FromSeconds(1));
        await b.BeatAsync(camera);

        var started = await HistoryOf(DeviceEventTypeTokens.CameraMotionStarted);
        started.Should().ContainSingle("a heartbeat at the second host joined the first host's stretch").Which.OccurredAt.Should().Be(Start);
        (await HistoryOf(DeviceEventTypeTokens.CameraMotionStopped)).Should().BeEmpty("the heartbeats have not stopped");
        Count(hosts, DeviceEventTypeTokens.CameraMotionStarted).Should().Be(1, "one start was published, on one host");
        FiresOf(CameraMotionEdge.Started).Should().ContainSingle().Which.Stretch.Should().Be(started[0].EventId);
        FiresOf(CameraMotionEdge.Stopped).Should().BeEmpty();

        await LetGateKeyLapse();
        a.Time.Advance(TimeSpan.FromSeconds(45));
        b.Time.Advance(TimeSpan.FromSeconds(45));
        await Eventually(async () => (await HistoryOf(DeviceEventTypeTokens.CameraMotionStopped)).Count > 0, "the stretch is stopped");
        await Settle();
        Advance(TimeSpan.FromMinutes(5));
        await Settle();

        var stopped = await HistoryOf(DeviceEventTypeTokens.CameraMotionStopped);
        stopped.Should().ContainSingle("however many closers raced, one stop was published");
        stopped[0].EventId.Should().Be(started[0].EventId, "the two rows of a stretch share its id");
        stopped[0].OccurredAt.Should().Be(Start.AddSeconds(5), "the stop reports the last heartbeat, which arrived at the other host");
        (await HistoryOf(DeviceEventTypeTokens.CameraMotionStarted)).Should().HaveCount(1);
        Count(hosts, DeviceEventTypeTokens.CameraMotionStopped).Should().Be(1);
        FiresOf(CameraMotionEdge.Started).Should().ContainSingle();
        FiresOf(CameraMotionEdge.Stopped).Should().ContainSingle().Which.Stretch.Should().Be(started[0].EventId);
    }

    [Fact]
    public async Task Stopping_the_host_that_started_the_stretch_still_yields_the_stop_from_the_other_host()
    {
        var a = await NewHost("A");
        var b = await NewHost("B");
        await a.BeatAsync(camera);
        Advance(TimeSpan.FromSeconds(2));
        await b.BeatAsync(camera);
        var started = await HistoryOf(DeviceEventTypeTokens.CameraMotionStarted);
        started.Should().ContainSingle();

        await a.StopAsync();
        await LetGateKeyLapse();
        b.Time.Advance(TimeSpan.FromSeconds(40));
        await Eventually(async () => (await HistoryOf(DeviceEventTypeTokens.CameraMotionStopped)).Count > 0, "the other host's probe stops the stretch");
        await Settle();
        b.Time.Advance(TimeSpan.FromMinutes(5));
        await Settle();

        var stopped = await HistoryOf(DeviceEventTypeTokens.CameraMotionStopped);
        stopped.Should().ContainSingle();
        stopped[0].EventId.Should().Be(started[0].EventId);
        stopped[0].OccurredAt.Should().Be(Start.AddSeconds(2), "the stop reports the last heartbeat, which the other host took");
        (await HistoryOf(DeviceEventTypeTokens.CameraMotionStarted)).Should().HaveCount(1);
        fires.Should().BeEquivalentTo(
            new[] { new Fire("A", CameraMotionEdge.Started, started[0].EventId!), new Fire("B", CameraMotionEdge.Stopped, started[0].EventId!) },
            "the start fired on the host that published it, and the stop on the host that outlived it");
    }
}
