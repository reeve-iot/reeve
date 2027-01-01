using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.Changes;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class KeepLastReportApartMigrationTests
{
    private const string BeforeMigration = "20261229201956_DropDeadSchemaAndAddForeignKeys";

    private static readonly DateTimeOffset Captured = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_times_and_the_version_of_every_stored_state_are_kept()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(The_times_and_the_version_of_every_stored_state_are_kept), ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration, cancellation);
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var reported = new DeviceSource(instanceId, "reported", "Light", null, Captured);
        var described = new DeviceSource(instanceId, "described", "Light", null, Captured);
        db.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Reported", null, reported, Captured));
        db.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), "Light", "Described", null, described, Captured));
        await db.SaveChangesAsync(cancellation);
        var seen = Captured.AddMinutes(5);
        var observed = Captured.AddSeconds(-3);
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
            $$"""
            INSERT INTO core.device_current_states
                (device_source_id, typed_state_json, "CapturedAtUtc", "LastSeenAtUtc", source_observed_at_utc, state_version)
            VALUES ({{reported.Id}}, '{"on": true}', {{Captured}}, {{seen}}, {{observed}}, 7),
                ({{described.Id}}, NULL, {{Captured}}, {{Captured}}, NULL, 0)
            """,
            cancellation));

        await db.Database.MigrateAsync(cancellation);

        var states = await db.DeviceCurrentStates.AsNoTracking().ToDictionaryAsync(state => state.DeviceSourceId, cancellation);
        states.Should().HaveCount(2);
        var kept = states[reported.Id];
        (kept.CapturedAtUtc, kept.LastSeenAtUtc, kept.SourceObservedAtUtc, kept.StateVersion)
            .Should().Be((Captured, seen, (DateTimeOffset?)observed, 7L));
        kept.TypedStateJson!.RootElement.GetProperty("on").GetBoolean().Should().BeTrue();
        (states[described.Id].StateVersion, states[described.Id].SourceObservedAtUtc).Should().Be((0L, (DateTimeOffset?)null));
    }
}
