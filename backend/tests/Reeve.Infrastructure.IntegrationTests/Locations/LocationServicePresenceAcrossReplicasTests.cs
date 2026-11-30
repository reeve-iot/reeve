using AwesomeAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Locations;

[Collection("InfrastructureIntegration")]
public sealed class LocationServicePresenceAcrossReplicasTests : IAsyncLifetime
{
    private const double HomeLat = 54.0;
    private const double HomeLon = 18.0;
    private const double AwayLat = 54.1;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly RedisContainerFixture _redisFixture;
    private readonly string _dbName = Guid.NewGuid().ToString("N");
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _triggerId = Guid.NewGuid();
    private readonly SaveRendezvous _rendezvous = new();
    private readonly List<WindowClaimRig> _rigs = [];
    private readonly List<ReeveDbContext> _contexts = [];
    private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
    private IConnectionMultiplexer _mux = null!;

    public LocationServicePresenceAcrossReplicasTests(RedisContainerFixture redisFixture)
    {
        _redisFixture = redisFixture;
    }

    public async ValueTask InitializeAsync()
    {
        _mux = await _redisFixture.ConnectAsync();
        var seed = TestDbContextFactory.Create(_dbName);
        _contexts.Add(seed);
        seed.SeedUser(_userId);
        seed.SeedHome(SeedIds.HomeId);
        seed.Homes.Single(h => h.Id == SeedIds.HomeId).UpdateLocation(HomeLat, HomeLon, 100);
        await seed.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var context in _contexts) await context.DisposeAsync();
        _rigs.ForEach(rig => rig.Dispose());
        await _mux.CloseAsync();
        _mux.Dispose();
    }

    [Fact]
    public async Task Two_fixes_that_change_presence_at_once_on_two_replicas_emit_and_run_the_change_once()
    {
        var (a, b) = (Replica(clockSkew: TimeSpan.Zero), Replica(clockSkew: TimeSpan.FromMilliseconds(3)));
        await a.Service.UpdateLocationAsync(_userId, null, Fix(AwayLat, _start), CancellationToken.None);

        _rendezvous.Arm(parties: 2);
        await Task.WhenAll(
                a.Service.UpdateLocationAsync(_userId, null, Fix(HomeLat, _start.AddSeconds(1)), CancellationToken.None),
                b.Service.UpdateLocationAsync(_userId, null, Fix(HomeLat, _start.AddSeconds(1)), CancellationToken.None))
            .WaitAsync(Patience);
        _rendezvous.Disarm();

        Arrivals(a, b).Should().ContainSingle("both replicas recorded one change, so one of them emits it");
        Runs(a, b).Should().Be(1);
    }

    [Fact]
    public async Task The_same_presence_change_made_again_on_the_other_replica_inside_the_window_runs_again()
    {
        var (a, b) = (Replica(clockSkew: TimeSpan.Zero), Replica(clockSkew: TimeSpan.FromMilliseconds(3)));
        await a.Service.UpdateLocationAsync(_userId, null, Fix(AwayLat, _start), CancellationToken.None);

        await a.Service.UpdateLocationAsync(_userId, null, Fix(HomeLat, _start.AddSeconds(1)), CancellationToken.None);
        await b.Service.UpdateLocationAsync(_userId, null, Fix(AwayLat, _start.AddSeconds(2)), CancellationToken.None);
        await b.Service.UpdateLocationAsync(_userId, null, Fix(HomeLat, _start.AddSeconds(3)), CancellationToken.None);

        var arrivals = Arrivals(a, b);
        arrivals.Should().HaveCount(2, "each arrival is its own change, emitted by the replica that served it");
        arrivals.Should().NotBeEmpty().And.OnlyContain(snapshot => !FireDedupKey.IsPayloadNamed(FireDedupKey.ForState(snapshot)),
            "the emitter's time names the change");
        Runs(a, b).Should().Be(2, "an identical presence payload on another replica is a new change, not a copy");
    }

    private sealed record PresenceReplica(LocationService Service, List<DeviceStateSnapshot> Published, Func<int> Runs);

    private PresenceReplica Replica(TimeSpan clockSkew)
    {
        var context = TestDbContextFactory.Create(_dbName, ensureFresh: false, ensureCreated: false, interceptors: [_rendezvous]);
        _contexts.Add(context);
        var rig = new WindowClaimRig(new RedisBackedClaims(_mux));
        _rigs.Add(rig);
        var dedup = new ReeveWorkflowFireDedup(rig.Claim, rig.Holder(_mux));
        var window = TimeSpan.FromSeconds(new Reeve.Infrastructure.Configuration.WorkflowOptions().Engine.FireDedupWindowSeconds);

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow + clockSkew);

        var published = new List<DeviceStateSnapshot>();
        var runs = 0;
        var feed = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        feed.Subscribe(async (snapshot, ct) =>
        {
            lock (published) published.Add(snapshot);
            if (IsHome(snapshot)
                && await dedup.TryClaimFireAsync(FireDedupKey.ScopedToTrigger(_triggerId, FireDedupKey.ForState(snapshot))!, window, ct))
            {
                Interlocked.Increment(ref runs);
            }
        });

        var service = new LocationService(
            context,
            Substitute.For<IDeviceRealtimeNotifier>(),
            feed,
            Substitute.For<IUserLocationFeed>(),
            clock,
            HomeConfigs.Over(context),
            rig.Claim);
        return new PresenceReplica(service, published, () => Volatile.Read(ref runs));
    }

    private static UpdateUserLocationRequest Fix(double latitude, DateTimeOffset at) =>
        new(latitude, HomeLon, null, 10, null, null, at, DeviceKind.Phone, "install-a", "Pixel 8");

    private static bool IsHome(DeviceStateSnapshot snapshot) =>
        snapshot.StateJson is { } json && json.Contains("\"home\"", StringComparison.Ordinal);

    private static List<DeviceStateSnapshot> Arrivals(params PresenceReplica[] replicas) =>
        [.. replicas.SelectMany(replica =>
        {
            lock (replica.Published) return replica.Published.Where(IsHome).ToList();
        })];

    private static int Runs(params PresenceReplica[] replicas) => replicas.Sum(replica => replica.Runs());

    private sealed class SaveRendezvous : SaveChangesInterceptor
    {
        private TaskCompletionSource? _allArrived;
        private int _remaining;

        public void Arm(int parties)
        {
            Volatile.Write(ref _remaining, parties);
            Volatile.Write(ref _allArrived, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        public void Disarm() => Volatile.Write(ref _allArrived, null);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _allArrived) is { } allArrived)
            {
                if (Interlocked.Decrement(ref _remaining) == 0)
                {
                    allArrived.TrySetResult();
                }

                await allArrived.Task.WaitAsync(Patience, cancellationToken);
            }

            return result;
        }
    }
}
