using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.IntegrationTests.Geofences;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveLocationReportTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    [Fact]
    public async Task A_report_without_a_home_position_keeps_the_presence_the_grain_holds()
    {
        var userId = await world.SeedMemberAsync();
        await using var database = world.Database();
        var rig = new GeofenceFireRig(userId);
        var service = new LocationService(
            database,
            Substitute.For<IDeviceRealtimeNotifier>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            rig,
            rig,
            world.Clock,
            HomeConfigs.Over(database),
            NullLogger<LocationService>.Instance,
            world.States);
        var request = new UpdateUserLocationRequest(
            50, 19, null, 100, null, null, DeviceRows.Start, DeviceKind.Phone, "pocket");
        await service.UpdateLocationAsync(userId, null, request);
        var sourceExternalId = LocationReporter.SourceId(DeviceKind.Phone, userId, "pocket");
        var source = await database.DeviceSources.AsNoTracking()
            .Where(found => found.ExternalId == sourceExternalId)
            .Select(found => new { found.Id, DeviceId = EF.Property<Guid>(found, "LogicalDeviceId") })
            .SingleAsync();
        var home = """{"presence":"home"}""";
        await database.Database.ExecuteSqlAsync(
            $"UPDATE core.device_current_states SET raw_payload_json = {home}::jsonb WHERE device_source_id = {source.Id}");
        await world.ReportAsync(
            new SeededDevice(source.DeviceId, source.Id, Guid.Empty, sourceExternalId, "pocket"),
            null, """{"presence":"away"}""");
        database.ChangeTracker.Clear();

        await service.UpdateLocationAsync(userId, null, request);

        var row = await world.RowAsync(source.Id);
        using var stored = JsonDocument.Parse(row!.RawJson!);
        stored.RootElement.GetProperty("presence").GetString().Should().Be("away");
    }
}
