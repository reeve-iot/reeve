using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class MarkWholeSupplyMetersMigrationTests
{
    private const string BeforeMigration = "20261230225620_KeepLastReportApartFromDeviceState";

    private static readonly DateTimeOffset Created = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Exactly_the_meters_that_were_main_meters_are_marked()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(Exactly_the_meters_that_were_main_meters_are_marked), ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration, cancellation);
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Sensor", "Meter", null,
            new DeviceSource(instanceId, "meter", "Sensor", null, Created), Created));
        await db.SaveChangesAsync(cancellation);
        var ids = new Dictionary<string, Guid>();

        async Task AddAsync(string name, UtilityType type = UtilityType.Electricity, string? parent = null, bool included = true)
        {
            var id = ids[name] = Guid.NewGuid();
            Guid? parentId = parent is null ? null : ids[parent];
            await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO utility.utility_meters
                    ("Id", "Name", "UtilityType", "SourceDeviceId", "SourceProperty", "Unit", "MeasurementKind",
                     "ParentMeterId", "IncludeInCalculations", "CreatedAtUtc", "UpdatedAtUtc")
                VALUES ({id}, {name}, {(int)type}, {deviceId}, 'energy', 'kWh', 0, {parentId}, {included}, {Created}, {Created})
                """,
                cancellation));
        }

        await AddAsync("house");
        await AddAsync("washer", parent: "house");
        await AddAsync("garage");
        await AddAsync("sub-distribution", parent: "house");
        await AddAsync("plug", parent: "sub-distribution");
        await AddAsync("excluded", included: false);
        await AddAsync("behind excluded", parent: "excluded");
        await AddAsync("behind an excluded child only");
        await AddAsync("excluded child", parent: "behind an excluded child only", included: false);
        await AddAsync("water under electricity");
        await AddAsync("water", UtilityType.Water, "water under electricity");
        await AddAsync("gas", UtilityType.Gas);
        await AddAsync("gas plug", UtilityType.Gas, "gas");

        await db.Database.MigrateAsync(cancellation);

        var marked = await db.UtilityMeters.AsNoTracking()
            .Where(meter => meter.MeasuresWholeSupply)
            .Select(meter => meter.Name)
            .ToListAsync(cancellation);
        marked.Should().BeEquivalentTo(["house", "behind an excluded child only"]);
    }
}
