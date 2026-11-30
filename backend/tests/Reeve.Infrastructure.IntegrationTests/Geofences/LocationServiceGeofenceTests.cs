using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.IntegrationTests;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Geofences;

[Collection("InfrastructureIntegration")]
public class LocationServiceGeofenceTests
{
    private const double EarthRadiusMeters = 6371e3;
    private readonly ReeveDbContext _dbContext = TestDbContextFactory.Create(Guid.NewGuid().ToString());
    private readonly IDeviceRealtimeNotifier _realtimeNotifier = Substitute.For<IDeviceRealtimeNotifier>();
    private readonly InfrastructureDeviceStateFeed _deviceStateFeed = new(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>());
    private readonly IUserLocationFeed _userLocationFeed = Substitute.For<IUserLocationFeed>();
    private readonly ISystemClock _systemClock = Substitute.For<ISystemClock>();
    private readonly List<UserLocationSnapshot> _publishedSnapshots = [];
    private readonly LocationService _service;
    private readonly Guid _userId = Guid.NewGuid();

    public LocationServiceGeofenceTests()
    {
        _dbContext.SeedUser(_userId);
        _service = new LocationService(
            _dbContext,
            _realtimeNotifier,
            _deviceStateFeed,
            _userLocationFeed,
            _systemClock,
            HomeConfigs.Over(_dbContext),
            WindowClaimRig.FirstWins());

        _systemClock.UtcNow.Returns(DateTimeOffset.UtcNow);
        _userLocationFeed
            .When(feed => feed.PublishAsync(Arg.Any<UserLocationSnapshot>(), Arg.Any<CancellationToken>()))
            .Do(call => _publishedSnapshots.Add(call.Arg<UserLocationSnapshot>()));
    }

    [Fact]
    public async Task UpdateLocationAsync_ShouldTriggerGeofenceEnter_WhenCrossingIntoGeofence()
    {
        var geofence = AddGeofence("Work", 52.0, 21.0, 100);
        await AddPreviousLocationAsync(53.0, 22.0);

        await _service.UpdateLocationAsync(_userId, null, CreateRequest(52.0, 21.0));

        GetPublishedGeofenceEvents().Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new GeofenceEvent(geofence.Id, geofence.Name, GeofenceEventType.Enter));
    }

    [Fact]
    public async Task UpdateLocationAsync_ShouldTriggerGeofenceLeave_WhenCrossingOutOfGeofence()
    {
        var geofence = AddGeofence("Work", 52.0, 21.0, 100);
        await AddPreviousLocationAsync(52.0, 21.0);

        await _service.UpdateLocationAsync(_userId, null, CreateRequest(53.0, 22.0));

        GetPublishedGeofenceEvents().Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new GeofenceEvent(geofence.Id, geofence.Name, GeofenceEventType.Leave));
    }

    [Fact]
    public async Task UpdateLocationAsync_DoesNotCrossAGeofence_OnAFixOlderThanTheReportersLatest()
    {
        AddGeofence("Home", 52.0, 21.0, 100);
        var latest = DateTimeOffset.UtcNow.AddMinutes(-1);
        await AddPreviousLocationAsync(52.0, 21.0, latest);

        await _service.UpdateLocationAsync(_userId, null, CreateRequest(53.0, 22.0, latest.AddMinutes(-15)));

        _publishedSnapshots.Should().BeEmpty("a fix replayed from before the latest one is not where the reporter is now");
        (await _dbContext.UserLocations.AsNoTracking().CountAsync(l => l.UserId == _userId)).Should().Be(2);

        await _service.UpdateLocationAsync(_userId, null, CreateRequest(53.0, 22.0, latest.AddSeconds(30)));

        GetPublishedGeofenceEvents().Should().ContainSingle().Which.EventType.Should().Be(GeofenceEventType.Leave);
    }

    [Fact]
    public async Task UpdateLocationAsync_ShouldTreatNearBoundaryAsInside()
    {
        var geofence = AddGeofence("Home", 52.0, 21.0, 100);
        await AddPreviousLocationAsync(53.0, 22.0);

        var boundaryLatitude = OffsetLatitude(52.0, 99.99);

        await _service.UpdateLocationAsync(_userId, null, CreateRequest(boundaryLatitude, 21.0));

        GetPublishedGeofenceEvents().Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new GeofenceEvent(geofence.Id, geofence.Name, GeofenceEventType.Enter));
    }

    [Fact]
    public async Task UpdateLocationAsync_ShouldTriggerOnlyMatchingGeofences_WhenMultipleGeofencesExist()
    {
        var first = AddGeofence("Office", 52.0, 21.0, 150);
        var second = AddGeofence("Gym", 52.0006, 21.0006, 150);
        AddGeofence("Airport", 50.0, 19.0, 150);
        await AddPreviousLocationAsync(53.0, 22.0);

        await _service.UpdateLocationAsync(_userId, null, CreateRequest(52.0005, 21.0005));

        GetPublishedGeofenceEvents().Should().BeEquivalentTo(
        [
            new GeofenceEvent(first.Id, first.Name, GeofenceEventType.Enter),
            new GeofenceEvent(second.Id, second.Name, GeofenceEventType.Enter)
        ]);
    }

    [Fact]
    public async Task UpdateLocationAsync_ShouldPublishNoGeofenceEvents_WhenNoGeofencesConfigured()
    {
        await AddPreviousLocationAsync(53.0, 22.0);

        await _service.UpdateLocationAsync(_userId, null, CreateRequest(52.0, 21.0));

        GetPublishedGeofenceEvents().Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateLocationAsync_ShouldPublishNoGeofenceEvents_WhenThereIsNoPreviousLocation()
    {
        AddGeofence("Work", 52.0, 21.0, 100);

        await _service.UpdateLocationAsync(_userId, null, CreateRequest(52.0, 21.0));

        GetPublishedGeofenceEvents().Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateLocationAsync_ShouldHandleOutOfRangeCoordinatesWithoutThrowing()
    {
        var geofence = AddGeofence("Work", 52.0, 21.0, 100);
        await AddPreviousLocationAsync(52.0, 21.0);

        var act = () => _service.UpdateLocationAsync(_userId, null, CreateRequest(400.0, 500.0));

        await act.Should().NotThrowAsync();
        GetPublishedGeofenceEvents().Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new GeofenceEvent(geofence.Id, geofence.Name, GeofenceEventType.Leave));
    }

    [Fact]
    public async Task UpdateLocationAsync_ShouldMatchReferenceHaversineEvaluation_ForPrefilteredQuery()
    {
        var random = new Random(12345);
        var geofences = new List<Geofence>();

        for (var index = 0; index < 250; index++)
        {
            geofences.Add(AddGeofence(
                $"G{index}",
                random.NextDouble() * 120 - 60,
                random.NextDouble() * 300 - 150,
                75 + random.NextDouble() * 425));
        }

        var targetOne = AddGeofence("Target-1", 52.0, 21.0, 150);
        var targetTwo = AddGeofence("Target-2", 52.0008, 21.0008, 160);
        geofences.Add(targetOne);
        geofences.Add(targetTwo);

        var previousLocation = CreateResponse(53.0, 22.0, DateTimeOffset.UtcNow.AddMinutes(-5));
        await AddPreviousLocationAsync(previousLocation.Latitude, previousLocation.Longitude, previousLocation.RecordedAtUtc);

        var currentRequest = CreateRequest(52.0007, 21.0007);

        await _service.UpdateLocationAsync(_userId, null, currentRequest);

        var expectedEvents = EvaluateUsingReferenceHaversine(geofences, currentRequest, previousLocation);
        GetPublishedGeofenceEvents().Should().BeEquivalentTo(expectedEvents);
    }

    [Fact]
    public async Task UpdateLocationAsync_EvaluatesAGeofenceAnotherMemberCreated_AndLatchesPerUser()
    {
        var creatorId = Guid.NewGuid();
        _dbContext.SeedUser(creatorId);
        var geofence = new Geofence(Guid.NewGuid(), "Creator's school", 52.0, 21.0, 100, creatorId);
        _dbContext.Geofences.Add(geofence);
        await AddPreviousLocationAsync(53.0, 22.0);

        await _service.UpdateLocationAsync(_userId, null, CreateRequest(52.0, 21.0));

        GetPublishedGeofenceEvents().Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new GeofenceEvent(geofence.Id, geofence.Name, GeofenceEventType.Enter),
                "a member's crossing of a household geofence is announced whoever created the zone");
        (await _dbContext.UserGeofenceSignals.SingleAsync(row => row.GeofenceId == geofence.Id)).UserId.Should().Be(_userId,
            "the direction latch belongs to the member who crossed, not to the creator");
    }

    [Fact]
    public void Model_ShouldDefine_GeofenceBoundingBoxIndexes()
    {
        var entityType = _dbContext.Model.FindEntityType(typeof(Geofence));

        entityType.Should().NotBeNull();
        entityType!.GetIndexes()
            .Select(index => string.Join(",", index.Properties.Select(property => property.Name)))
            .Should()
            .Contain("UserId,MinLatitude,MaxLatitude")
            .And.Contain("UserId,MinLongitude,MaxLongitude");
    }

    private Geofence AddGeofence(string name, double latitude, double longitude, double radiusMeters)
    {
        var geofence = new Geofence(Guid.NewGuid(), name, latitude, longitude, radiusMeters, _userId);
        _dbContext.Geofences.Add(geofence);
        return geofence;
    }

    private async Task AddPreviousLocationAsync(double latitude, double longitude, DateTimeOffset? recordedAtUtc = null)
    {
        _dbContext.UserLocations.Add(new UserLocation(
            Guid.NewGuid(),
            _userId,
            latitude,
            longitude,
            0,
            10,
            0,
            0,
            recordedAtUtc ?? DateTimeOffset.UtcNow.AddMinutes(-10)));

        await _dbContext.SaveChangesAsync();
    }

    private static UpdateUserLocationRequest CreateRequest(double latitude, double longitude, DateTimeOffset? recordedAtUtc = null) =>
        new(latitude, longitude, 0, 10, null, null, recordedAtUtc ?? DateTimeOffset.UtcNow);

    private UserLocationResponse CreateResponse(double latitude, double longitude, DateTimeOffset recordedAtUtc) =>
        new(_userId, latitude, longitude, 0, 10, 0, 0, recordedAtUtc, DeviceKind.Phone, null);

    private IReadOnlyCollection<GeofenceEvent> GetPublishedGeofenceEvents()
    {
        _publishedSnapshots.Should().ContainSingle();
        return _publishedSnapshots.Single().GeofenceEvents;
    }

    private static IReadOnlyCollection<GeofenceEvent> EvaluateUsingReferenceHaversine(
        IReadOnlyCollection<Geofence> geofences,
        UpdateUserLocationRequest currentLocation,
        UserLocationResponse previousLocation)
    {
        var events = new List<GeofenceEvent>();

        foreach (var geofence in geofences)
        {
            var currentDistance = CalculateDistance(currentLocation.Latitude!.Value, currentLocation.Longitude!.Value, geofence.Latitude, geofence.Longitude);
            var previousDistance = CalculateDistance(previousLocation.Latitude, previousLocation.Longitude, geofence.Latitude, geofence.Longitude);
            var isCurrentlyInside = currentDistance <= geofence.RadiusMeters;
            var wasPreviouslyInside = previousDistance <= geofence.RadiusMeters;

            if (!wasPreviouslyInside && isCurrentlyInside)
            {
                events.Add(new GeofenceEvent(geofence.Id, geofence.Name, GeofenceEventType.Enter));
            }
            else if (wasPreviouslyInside && !isCurrentlyInside)
            {
                events.Add(new GeofenceEvent(geofence.Id, geofence.Name, GeofenceEventType.Leave));
            }
        }

        return events;
    }

    private static double CalculateDistance(double lat1, double lon1, double lat2, double lon2)
    {
        var phi1 = DegreesToRadians(lat1);
        var phi2 = DegreesToRadians(lat2);
        var deltaPhi = DegreesToRadians(lat2 - lat1);
        var deltaLambda = DegreesToRadians(lon2 - lon1);

        var a = Math.Sin(deltaPhi / 2) * Math.Sin(deltaPhi / 2)
            + Math.Cos(phi1) * Math.Cos(phi2)
            * Math.Sin(deltaLambda / 2) * Math.Sin(deltaLambda / 2);
        var c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));

        return EarthRadiusMeters * c;
    }

    private static double OffsetLatitude(double latitude, double meters) =>
        latitude + RadiansToDegrees(meters / EarthRadiusMeters);

    private static double DegreesToRadians(double degrees) => degrees * Math.PI / 180d;

    private static double RadiansToDegrees(double radians) => radians * 180d / Math.PI;
}
