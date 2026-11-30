using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Geofences;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Geofences;

[Collection("InfrastructureIntegration")]
public class LocationServiceGeofenceCoalescingTests
{
    private const double HomeLat = 52.0;
    private const double HomeLon = 21.0;
    private const double AwayLat = 53.0;
    private const double AwayLon = 22.0;

    private readonly string dbKey = Guid.NewGuid().ToString();
    private readonly ReeveDbContext dbContext;
    private readonly IUserLocationFeed userLocationFeed = Substitute.For<IUserLocationFeed>();
    private readonly ISystemClock systemClock = Substitute.For<ISystemClock>();
    private readonly List<UserLocationSnapshot> published = [];
    private readonly LocationService service;
    private readonly Guid userId = Guid.NewGuid();
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;

    public LocationServiceGeofenceCoalescingTests()
    {
        dbContext = TestDbContextFactory.Create(dbKey);
        dbContext.SeedUser(userId);
        systemClock.UtcNow.Returns(now);
        userLocationFeed
            .When(feed => feed.PublishAsync(Arg.Any<UserLocationSnapshot>(), Arg.Any<CancellationToken>()))
            .Do(call => published.Add(call.Arg<UserLocationSnapshot>()));

        service = new LocationService(
            dbContext,
            Substitute.For<IDeviceRealtimeNotifier>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            userLocationFeed,
            systemClock,
            HomeConfigs.Over(dbContext),
            WindowClaimRig.FirstWins());
    }

    private Guid AddHomeGeofence()
    {
        var geofence = new Geofence(Guid.NewGuid(), "Home", HomeLat, HomeLon, 200, userId);
        dbContext.Geofences.Add(geofence);
        dbContext.SaveChanges();
        return geofence.Id;
    }

    private Task ReportAsync(string label, double latitude, double longitude, DateTimeOffset at)
    {
        systemClock.UtcNow.Returns(at);
        return service.UpdateLocationAsync(userId, null,
            new UpdateUserLocationRequest(latitude, longitude, null, 10, null, null, at, DeviceKind.Phone, label, label),
            CancellationToken.None);
    }

    private IReadOnlyList<GeofenceEvent> Events =>
        published.SelectMany(snapshot => snapshot.GeofenceEvents).ToList();

    [Fact]
    public async Task Two_handsets_arriving_together_fire_one_enter()
    {
        AddHomeGeofence();
        await ReportAsync("install-a", AwayLat, AwayLon, now);
        await ReportAsync("install-b", AwayLat, AwayLon, now);
        published.Clear();

        await ReportAsync("install-a", HomeLat, HomeLon, now.AddMinutes(10));
        await ReportAsync("install-b", HomeLat, HomeLon, now.AddMinutes(14));

        Events.Should().ContainSingle()
            .Which.EventType.Should().Be(GeofenceEventType.Enter);
    }

    [Fact]
    public async Task A_handset_left_at_home_never_fires()
    {
        AddHomeGeofence();
        await ReportAsync("install-a", HomeLat, HomeLon, now);
        await ReportAsync("install-b", HomeLat, HomeLon, now);
        published.Clear();

        await ReportAsync("install-a", AwayLat, AwayLon, now.AddMinutes(10));
        await ReportAsync("install-b", HomeLat, HomeLon, now.AddMinutes(11));
        await ReportAsync("install-b", HomeLat, HomeLon, now.AddMinutes(16));

        Events.Should().ContainSingle()
            .Which.EventType.Should().Be(GeofenceEventType.Leave);
    }

    [Fact]
    public async Task The_suppressed_handsets_fix_is_still_persisted()
    {
        AddHomeGeofence();
        await ReportAsync("install-a", AwayLat, AwayLon, now);
        await ReportAsync("install-b", AwayLat, AwayLon, now);

        await ReportAsync("install-a", HomeLat, HomeLon, now.AddMinutes(10));
        await ReportAsync("install-b", HomeLat, HomeLon, now.AddMinutes(14));

        var suppressed = await dbContext.UserLocations
            .Where(fix => fix.UserId == userId && fix.ReporterLabel == "install-b")
            .OrderByDescending(fix => fix.RecordedAtUtc)
            .FirstAsync();
        suppressed.Latitude.Should().Be(HomeLat, "the second handset's fix must survive losing the latch race");

        dbContext.UserLocations.Count(fix => fix.UserId == userId).Should().Be(4);
    }

    [Fact]
    public async Task Two_replicas_crossing_at_once_fire_once_and_lose_no_fix()
    {
        var geofenceId = AddHomeGeofence();

        var secondContext = TestDbContextFactory.Create(dbKey, ensureFresh: false, ensureCreated: false);
        var secondFeed = Substitute.For<IUserLocationFeed>();
        var secondPublished = new List<UserLocationSnapshot>();
        secondFeed
            .When(feed => feed.PublishAsync(Arg.Any<UserLocationSnapshot>(), Arg.Any<CancellationToken>()))
            .Do(call => secondPublished.Add(call.Arg<UserLocationSnapshot>()));
        var secondClock = Substitute.For<ISystemClock>();
        var secondService = new LocationService(
            secondContext,
            Substitute.For<IDeviceRealtimeNotifier>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            secondFeed,
            secondClock,
            HomeConfigs.Over(secondContext),
            WindowClaimRig.FirstWins());

        await ReportAsync("install-a", AwayLat, AwayLon, now);
        secondClock.UtcNow.Returns(now);
        await secondService.UpdateLocationAsync(userId, null,
            new UpdateUserLocationRequest(AwayLat, AwayLon, null, 10, null, null, now, DeviceKind.Phone, "install-b", "install-b"),
            CancellationToken.None);
        published.Clear();
        secondPublished.Clear();

        var arrival = now.AddMinutes(10);
        systemClock.UtcNow.Returns(arrival);
        secondClock.UtcNow.Returns(arrival);

        await Task.WhenAll(
            service.UpdateLocationAsync(userId, null,
                new UpdateUserLocationRequest(HomeLat, HomeLon, null, 10, null, null, arrival, DeviceKind.Phone, "install-a", "install-a"),
                CancellationToken.None),
            secondService.UpdateLocationAsync(userId, null,
                new UpdateUserLocationRequest(HomeLat, HomeLon, null, 10, null, null, arrival, DeviceKind.Phone, "install-b", "install-b"),
                CancellationToken.None));

        var enters = published.Concat(secondPublished)
            .SelectMany(snapshot => snapshot.GeofenceEvents)
            .Where(fired => fired.GeofenceId == geofenceId && fired.EventType == GeofenceEventType.Enter)
            .ToList();
        enters.Should().ContainSingle("exactly one replica may announce the arrival");

        secondContext.ChangeTracker.Clear();
        var arrivals = await secondContext.UserLocations
            .Where(fix => fix.UserId == userId && fix.RecordedAtUtc == arrival)
            .Select(fix => fix.ReporterLabel)
            .ToListAsync();
        arrivals.Should().BeEquivalentTo(["install-a", "install-b"]);
    }

    [Fact]
    public async Task An_unlabelled_handset_is_judged_against_its_own_previous_fix()
    {
        AddHomeGeofence();
        await service.UpdateLocationAsync(userId, null,
            new UpdateUserLocationRequest(HomeLat, HomeLon, null, 10, null, null, now, DeviceKind.Phone, null, null),
            CancellationToken.None);
        await ReportAsync("install-a", AwayLat, AwayLon, now);
        published.Clear();

        systemClock.UtcNow.Returns(now.AddMinutes(10));
        await service.UpdateLocationAsync(userId, null,
            new UpdateUserLocationRequest(AwayLat, AwayLon, null, 10, null, null, now.AddMinutes(10), DeviceKind.Phone, null, null),
            CancellationToken.None);

        Events.Should().ContainSingle()
            .Which.EventType.Should().Be(GeofenceEventType.Leave);
    }

    [Fact]
    public async Task Moving_the_zone_does_not_swallow_the_next_real_crossing()
    {
        var geofenceId = AddHomeGeofence();
        await ReportAsync("install-a", AwayLat, AwayLon, now);
        await ReportAsync("install-a", HomeLat, HomeLon, now.AddMinutes(5));
        Events.Should().ContainSingle().Which.EventType.Should().Be(GeofenceEventType.Enter);
        published.Clear();

        var geofences = new GeofenceService(dbContext);
        await geofences.UpdateGeofenceAsync(
            geofenceId, new UpdateGeofenceRequest("Home", AwayLat, AwayLon, 200), CancellationToken.None);

        await ReportAsync("install-a", AwayLat, AwayLon, now.AddMinutes(10));

        Events.Should().ContainSingle()
            .Which.EventType.Should().Be(GeofenceEventType.Enter);
    }

    [Fact]
    public async Task A_reinstalled_handset_announces_nothing_by_itself()
    {
        AddHomeGeofence();
        await ReportAsync("install-old", HomeLat, HomeLon, now);
        await ReportAsync("install-old", AwayLat, AwayLon, now.AddMinutes(5));
        Events.Should().ContainSingle().Which.EventType.Should().Be(GeofenceEventType.Leave);
        published.Clear();

        await ReportAsync("install-new", HomeLat, HomeLon, now.AddMinutes(10));

        Events.Should().BeEmpty("a reporter with no previous fix crossed nothing");

        await ReportAsync("install-new", AwayLat, AwayLon, now.AddMinutes(20));
        Events.Should().BeEmpty("the latch already read outside — one departure is swallowed");

        await ReportAsync("install-new", HomeLat, HomeLon, now.AddMinutes(30));
        Events.Should().ContainSingle().Which.EventType.Should().Be(GeofenceEventType.Enter);
    }

    [Fact]
    public async Task A_freshly_installed_handset_left_at_home_never_announces_an_arrival()
    {
        AddHomeGeofence();
        await ReportAsync("carried", HomeLat, HomeLon, now);
        await ReportAsync("carried", AwayLat, AwayLon, now.AddMinutes(5));
        Events.Should().ContainSingle().Which.EventType.Should().Be(GeofenceEventType.Leave);
        published.Clear();

        await ReportAsync("left-at-home", HomeLat, HomeLon, now.AddMinutes(10));
        Events.Should().BeEmpty("nobody arrived — that handset never went anywhere");

        await ReportAsync("carried", HomeLat, HomeLon, now.AddMinutes(20));
        Events.Should().ContainSingle().Which.EventType.Should().Be(GeofenceEventType.Enter);
    }

    [Fact]
    public async Task A_first_ever_fix_stays_silent()
    {
        AddHomeGeofence();

        await ReportAsync("install-a", HomeLat, HomeLon, now);

        Events.Should().BeEmpty();
    }

    [Fact]
    public async Task A_return_trip_fires_both_directions()
    {
        AddHomeGeofence();
        await ReportAsync("install-a", HomeLat, HomeLon, now);
        published.Clear();

        await ReportAsync("install-a", AwayLat, AwayLon, now.AddMinutes(10));
        await ReportAsync("install-a", HomeLat, HomeLon, now.AddMinutes(20));

        Events.Select(fired => fired.EventType).Should()
            .Equal(GeofenceEventType.Leave, GeofenceEventType.Enter);
    }
}
