using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Infrastructure.IntegrationTests.Geofences;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Locations;

[Collection("InfrastructureIntegration")]
public class LocationServicePresenceFreshnessTests
{
    private readonly ReeveDbContext dbContext = TestDbContextFactory.Create(Guid.NewGuid().ToString());
    private readonly ISystemClock systemClock = Substitute.For<ISystemClock>();
    private readonly LocationService service;
    private readonly Guid userId = Guid.NewGuid();
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;

    private DateTimeOffset clockNow;

    public LocationServicePresenceFreshnessTests()
    {
        clockNow = now;
        dbContext.SeedUser(userId);
        systemClock.UtcNow.Returns(_ => clockNow);
        service = new LocationService(
            dbContext,
            Substitute.For<IDeviceRealtimeNotifier>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new GeofenceFireRig(userId),
            new GeofenceFireRig(userId),
            systemClock,
            HomeConfigs.Over(dbContext),
            NullLogger<LocationService>.Instance,
            new FakeLiveDeviceStates());
    }

    private static UpdateUserLocationRequest Request(double latitude, DateTimeOffset at, double longitude = 18.6) =>
        new(latitude, longitude, null, 10, null, null, at, DeviceKind.Phone, "install-a", "Pixel 8");

    private void SeedHomeAt(double? latitude, double? longitude)
    {
        dbContext.SeedHome(SeedIds.HomeId);
        var home = dbContext.Homes.Single(h => h.Id == SeedIds.HomeId);
        home.UpdateLocation(latitude, longitude, 100);
        dbContext.SaveChanges();
    }

    private async Task<Reeve.Domain.Entities.DeviceCurrentState?> ReadPresenceStateAsync()
    {
        var source = await dbContext.DeviceSources
            .AsNoTracking()
            .SingleOrDefaultAsync(s => s.ExternalId == $"phone_{userId}_install-a");
        return source is null
            ? null
            : await dbContext.DeviceCurrentStates.AsNoTracking().SingleOrDefaultAsync(s => s.DeviceSourceId == source.Id);
    }

    [Fact]
    public async Task A_fix_records_the_state_row_even_when_the_home_has_no_coordinates()
    {
        await service.UpdateLocationAsync(userId, null, Request(54.1, now), CancellationToken.None);

        var state = await ReadPresenceStateAsync();

        state.Should().NotBeNull("freshness reads this row — without it a reporting handset is labelled unknown forever");
        state!.LastSeenAtUtc.Should().BeCloseTo(now, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task A_later_fix_advances_the_state_row_when_the_home_has_no_coordinates()
    {
        await service.UpdateLocationAsync(userId, null, Request(54.1, now), CancellationToken.None);

        clockNow = now.AddMinutes(30);
        await service.UpdateLocationAsync(userId, null, Request(54.2, clockNow), CancellationToken.None);

        var state = await ReadPresenceStateAsync();

        state.Should().NotBeNull();
        state!.LastSeenAtUtc.Should().BeCloseTo(now.AddMinutes(30), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task A_fix_with_no_home_keeps_the_presence_value_the_device_already_had()
    {
        SeedHomeAt(54.1, 18.6);
        await service.UpdateLocationAsync(userId, null, Request(54.1, now), CancellationToken.None);

        SeedHomeAt(null, null);
        clockNow = now.AddMinutes(30);
        await service.UpdateLocationAsync(userId, null, Request(54.1, clockNow), CancellationToken.None);

        var state = await ReadPresenceStateAsync();

        state.Should().NotBeNull();
        state!.LastSeenAtUtc.Should().BeCloseTo(now.AddMinutes(30), TimeSpan.FromSeconds(1));
        state.RawPayloadJson!.RootElement.GetProperty("presence").GetString()
            .Should().Be("home", "a fix that cannot be classified must not erase the last classification");
        state.CapturedAtUtc.Should().BeCloseTo(now, TimeSpan.FromSeconds(1),
            "the payload was captured when the home still had coordinates — only the contact is new");
    }

    [Fact]
    public async Task A_configured_home_still_writes_the_presence_value()
    {
        SeedHomeAt(54.1, 18.6);

        await service.UpdateLocationAsync(userId, null, Request(54.1, now), CancellationToken.None);

        var state = await ReadPresenceStateAsync();

        state.Should().NotBeNull();
        state!.RawPayloadJson!.RootElement.GetProperty("presence").GetString().Should().Be("home");
        state.CapturedAtUtc.Should().BeCloseTo(now, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task A_fix_older_than_the_reporters_latest_is_history_and_does_not_change_presence()
    {
        SeedHomeAt(54.1, 18.6);
        await service.UpdateLocationAsync(userId, null, Request(54.1, now), CancellationToken.None);

        clockNow = now.AddMinutes(1);
        await service.UpdateLocationAsync(userId, null, Request(55.5, now.AddMinutes(-20)), CancellationToken.None);

        var state = await ReadPresenceStateAsync();
        state!.RawPayloadJson!.RootElement.GetProperty("presence").GetString()
            .Should().Be("home", "a fix captured before the one already applied says where the phone was, not where it is");
        (await dbContext.DeviceStateEvents.AsNoTracking().CountAsync(e => e.StateProperty == "presence" && e.NewValue == "away"))
            .Should().Be(0);
        (await dbContext.UserLocations.AsNoTracking().CountAsync(l => l.UserId == userId))
            .Should().Be(2, "the late fix is still kept as history");

        clockNow = now.AddMinutes(2);
        await service.UpdateLocationAsync(userId, null, Request(55.5, clockNow), CancellationToken.None);

        (await ReadPresenceStateAsync())!.RawPayloadJson!.RootElement.GetProperty("presence").GetString()
            .Should().Be("away", "a newer fix still drives presence");
    }

    [Fact]
    public async Task A_phone_clock_running_fast_neither_replays_its_backlog_nor_freezes_presence()
    {
        SeedHomeAt(54.1, 18.6);
        var phoneAhead = TimeSpan.FromMinutes(10);

        await service.UpdateLocationAsync(userId, null,
            Request(54.1, now + phoneAhead) with { SentAtUtc = now + phoneAhead }, CancellationToken.None);

        clockNow = now.AddSeconds(1);
        await service.UpdateLocationAsync(userId, null,
            Request(55.5, now.AddMinutes(-4) + phoneAhead) with { SentAtUtc = clockNow + phoneAhead },
            CancellationToken.None);

        (await ReadPresenceStateAsync())!.RawPayloadJson!.RootElement.GetProperty("presence").GetString()
            .Should().Be("home", "the backlog fix was captured before the newest one, whatever the phone's clock says");

        clockNow = now.AddMinutes(1);
        await service.UpdateLocationAsync(userId, null,
            Request(55.5, clockNow + phoneAhead) with { SentAtUtc = clockNow + phoneAhead }, CancellationToken.None);

        (await ReadPresenceStateAsync())!.RawPayloadJson!.RootElement.GetProperty("presence").GetString()
            .Should().Be("away", "a fix captured after the newest one drives presence at once");
    }

    [Fact]
    public async Task A_home_at_zero_latitude_and_longitude_is_a_location_that_classifies_presence()
    {
        SeedHomeAt(0, 0);

        await service.UpdateLocationAsync(userId, null, Request(0, now, longitude: 0), CancellationToken.None);

        var state = await ReadPresenceStateAsync();

        state.Should().NotBeNull();
        state!.RawPayloadJson!.RootElement.GetProperty("presence").GetString().Should().Be("home");
    }
}
