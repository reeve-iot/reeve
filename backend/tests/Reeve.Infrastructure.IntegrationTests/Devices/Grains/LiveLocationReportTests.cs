using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Geofences.Reconciling;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.IntegrationTests.Geofences;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveLocationReportTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    private const double HomeLatitude = 50;
    private const double AwayLatitude = 51;

    [Fact]
    public async Task A_report_without_a_home_position_reports_the_presence_the_grain_holds_again()
    {
        var userId = await world.SeedMemberAsync();
        await using var database = world.Database();
        var service = Service(database, userId, HomeConfigs.Over(database), world.States);
        var request = Request(HomeLatitude, DeviceRows.Start);
        await service.UpdateLocationAsync(userId, null, request);
        await world.Writer.FlushAsync(CancellationToken.None);
        var source = await SourceAsync(database, userId);
        var home = """{"presence":"home"}""";
        await database.Database.ExecuteSqlAsync(
            $"UPDATE core.device_current_states SET raw_payload_json = {home}::jsonb WHERE device_source_id = {source.SourceId}");
        var reporter = new SeededDevice(source.DeviceId, source.SourceId, Guid.Empty, source.ExternalId, "pocket");
        await world.ReportAsync(reporter, null, """{"presence":"away"}""");
        await world.Writer.FlushAsync(CancellationToken.None);
        var before = (await world.RowAsync(source.SourceId))!;
        database.ChangeTracker.Clear();
        var later = DeviceRows.Start.AddMinutes(10);

        try
        {
            world.Clock.UtcNow = later;
            await service.UpdateLocationAsync(userId, null, request);
        }
        finally
        {
            world.Clock.UtcNow = DeviceRows.Start;
        }

        await world.Writer.FlushAsync(CancellationToken.None);
        var kept = (await world.RowAsync(source.SourceId))!;
        Presence(kept.RawJson).Should().Be("away");
        kept.CapturedAtUtc.Should().Be(later);
        kept.Version.Should().BeGreaterThan(before.Version);
        (await LastSeenAsync(database, source.SourceId)).Should().Be(later);

        await world.ReportAsync(reporter, null, """{"presence":"home"}""");
        await world.Writer.FlushAsync(CancellationToken.None);
        var reported = (await world.RowAsync(source.SourceId))!;
        Presence(reported.RawJson).Should().Be("home");
        reported.Version.Should().BeGreaterThan(kept.Version);
        (await LastSeenAsync(database, source.SourceId)).Should().Be(later);
    }

    [Fact]
    public async Task A_known_phone_whose_grain_does_not_answer_leaves_nothing_behind_and_the_retry_stores_and_announces()
    {
        var userId = await world.SeedMemberAsync();
        var home = HomeConfigs.Of(HomeConfigGroup.Unset with
        {
            Latitude = HomeLatitude, Longitude = 19, RadiusMeters = 100,
        });
        var published = new List<string>();
        var feed = new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>());
        feed.Subscribe((snapshot, _) =>
        {
            lock (published) { published.Add(snapshot.StateJson!); }
            return Task.CompletedTask;
        });
        await using (var database = world.Database())
        {
            await Service(database, userId, home, world.States, feed)
                .UpdateLocationAsync(userId, null, Request(AwayLatitude, DeviceRows.Start));
        }

        await world.Writer.FlushAsync(CancellationToken.None);
        await using var check = world.Database();
        var source = await SourceAsync(check, userId);
        published.Clear();
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.Returns(_ => throw new InvalidOperationException("no grain answers"));
        var request = Request(HomeLatitude, DeviceRows.Start.AddSeconds(1));
        try
        {
            world.Clock.UtcNow = DeviceRows.Start.AddSeconds(1);
            await using (var database = world.Database())
            {
                var act = () => Service(database, userId, home, new GrainDeviceStates(cluster, world.Writer, world.Replicas, world.Lifetime), feed)
                    .UpdateLocationAsync(userId, null, request);

                await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("no grain answers");
            }

            (await check.UserLocations.AsNoTracking().CountAsync(location => location.UserId == userId)).Should().Be(1);
            (await PresenceEventsAsync(check, source.DeviceId)).Should().Equal("away");
            published.Should().BeEmpty();
            Presence((await world.RowAsync(source.SourceId))!.RawJson).Should().Be("away");

            await using (var database = world.Database())
            {
                await Service(database, userId, home, world.States, feed).UpdateLocationAsync(userId, null, request);
            }
        }
        finally
        {
            world.Clock.UtcNow = DeviceRows.Start;
        }

        (await world.HeldAsync(source.DeviceId, source.SourceId)).RawPayloadJson.Should().Contain("home");
        await world.Writer.FlushAsync(CancellationToken.None);
        Presence((await world.RowAsync(source.SourceId))!.RawJson).Should().Be("home");
        (await check.UserLocations.AsNoTracking().CountAsync(location => location.UserId == userId)).Should().Be(2);
        (await PresenceEventsAsync(check, source.DeviceId)).Should().Equal("away", "home");
        published.Should().ContainSingle().Which.Should().Contain("home");
    }

    [Fact]
    public async Task The_first_report_of_a_phone_whose_grain_does_not_answer_leaves_its_device_and_the_repeat_sets_the_presence()
    {
        var userId = await world.SeedMemberAsync();
        var home = HomeConfigs.Of(HomeConfigGroup.Unset with
        {
            Latitude = HomeLatitude, Longitude = 19, RadiusMeters = 100,
        });
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.Returns(_ => throw new InvalidOperationException("no grain answers"));
        var request = Request(HomeLatitude, DeviceRows.Start);
        await using (var database = world.Database())
        {
            var act = () => Service(database, userId, home, new GrainDeviceStates(cluster, world.Writer, world.Replicas, world.Lifetime))
                .UpdateLocationAsync(userId, null, request);

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("no grain answers");
        }

        await using var check = world.Database();
        var source = await SourceAsync(check, userId);
        (await PresenceEventsAsync(check, source.DeviceId)).Should().BeEmpty();

        await using (var database = world.Database())
        {
            await Service(database, userId, home, world.States).UpdateLocationAsync(userId, null, request);
        }

        (await SourceAsync(check, userId)).Should().Be(source);
        (await PresenceEventsAsync(check, source.DeviceId)).Should().Equal("home");
        Presence((await world.HeldAsync(source.DeviceId, source.SourceId)).RawPayloadJson).Should().Be("home");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public async Task A_report_reads_the_last_position_the_device_and_its_person_only(int zones)
    {
        var userId = await world.SeedMemberAsync();
        var home = HomeConfigs.Of(HomeConfigGroup.Unset with { Latitude = HomeLatitude, Longitude = 19, RadiusMeters = 100 });
        var geofences = new SettableConfigView<GeofenceState>(new GeofenceState(
            [.. Enumerable.Range(0, zones).Select(_ => new GeofenceArea(Guid.NewGuid(), 10, 10, 100, 9.9, 10.1, 9.9, 10.1))]));
        await ReportAsync(HomeLatitude, 0);

        var samePlace = await ReportAsync(HomeLatitude, 1);
        var littleFurther = await ReportAsync(HomeLatitude + 0.0001, 2);
        var leavingHome = await ReportAsync(AwayLatitude, 3);

        new[] { samePlace, littleFurther, leavingHome }.Should().AllSatisfy(statements =>
        {
            statements.Count(sql => sql.StartsWith("SELECT", StringComparison.Ordinal)).Should().Be(3);
            statements.Should().HaveCount(4);
        });

        async Task<IReadOnlyList<string>> ReportAsync(double latitude, int minute)
        {
            var counter = new IntegrationTests.CommandCounter();
            await using var database = world.Database(counter);
            try
            {
                world.Clock.UtcNow = DeviceRows.Start.AddMinutes(minute);
                await Service(database, userId, home, world.States, geofences: geofences)
                    .UpdateLocationAsync(userId, null, Request(latitude, world.Clock.UtcNow));
            }
            finally
            {
                world.Clock.UtcNow = DeviceRows.Start;
            }

            return counter.Commands;
        }
    }

    private static UpdateUserLocationRequest Request(double latitude, DateTimeOffset at) =>
        new(latitude, 19, null, 100, null, null, at, DeviceKind.Phone, "pocket");

    private static string? Presence(string? rawJson)
    {
        using var document = JsonDocument.Parse(rawJson!);
        return document.RootElement.GetProperty("presence").GetString();
    }

    private static async Task<(Guid SourceId, Guid DeviceId, string ExternalId)> SourceAsync(ReeveDbContext database, Guid userId)
    {
        var externalId = LocationReporter.SourceId(DeviceKind.Phone, userId, "pocket");
        var source = await database.DeviceSources.AsNoTracking()
            .Where(found => found.ExternalId == externalId)
            .Select(found => new { found.Id, DeviceId = EF.Property<Guid>(found, "LogicalDeviceId") })
            .SingleAsync();
        return (source.Id, source.DeviceId, externalId);
    }

    private static Task<DateTimeOffset> LastSeenAsync(ReeveDbContext database, Guid sourceId) =>
        database.DeviceCurrentStates.AsNoTracking()
            .Where(state => state.DeviceSourceId == sourceId)
            .Select(state => state.LastSeenAtUtc)
            .SingleAsync();

    private static Task<List<string>> PresenceEventsAsync(ReeveDbContext database, Guid deviceId) =>
        database.DeviceStateEvents.AsNoTracking()
            .Where(entry => entry.LogicalDeviceId == deviceId && entry.StateProperty == "presence")
            .OrderBy(entry => entry.OccurredAtUtc)
            .Select(entry => entry.NewValue!)
            .ToListAsync();

    private LocationService Service(
        ReeveDbContext database, Guid userId, IFeatureConfig<HomeConfig> home, ILiveDeviceStates states,
        InfrastructureDeviceStateFeed? feed = null, IConfigView<GeofenceState>? geofences = null)
    {
        var rig = new GeofenceFireRig(userId);
        return new LocationService(
            database,
            Substitute.For<IDeviceRealtimeNotifier>(),
            feed ?? new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            rig,
            rig,
            geofences ?? new StoredGeofences(database),
            world.Clock,
            home,
            NullLogger<LocationService>.Instance,
            states);
    }
}
