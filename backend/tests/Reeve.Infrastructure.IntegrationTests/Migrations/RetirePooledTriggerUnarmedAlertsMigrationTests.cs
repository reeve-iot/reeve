using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class RetirePooledTriggerUnarmedAlertsMigrationTests
{
    private const string BeforeMigration = "20261215105021_AddPluginPoolApplications";
    private const string Retired = "automation.pooled_trigger_unarmed";
    private static readonly DateTimeOffset Moment = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task An_open_alert_of_the_retired_kind_is_resolved_and_an_open_alert_of_another_kind_is_left_open()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(An_open_alert_of_the_retired_kind_is_resolved_and_an_open_alert_of_another_kind_is_left_open), ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration);
        var retired = Row(Retired, "a");
        var kept = Row("automation.trigger_unarmed", "b");
        db.Set<AlertRow>().AddRange(retired, kept);
        await db.SaveChangesAsync();

        await db.Database.MigrateAsync();

        db.ChangeTracker.Clear();
        var rows = await db.Set<AlertRow>().AsNoTracking().ToDictionaryAsync(row => row.Id);
        rows[retired.Id].State.Should().Be(AlertState.Resolved);
        rows[retired.Id].Active.Should().BeFalse();
        rows[retired.Id].ResolvedAtUtc.Should().NotBeNull();
        rows[kept.Id].State.Should().Be(AlertState.Open);
        rows[kept.Id].Active.Should().BeTrue();
    }

    private static AlertRow Row(string kind, string fingerprint) => new()
    {
        Id = Guid.NewGuid(),
        Fingerprint = fingerprint,
        Kind = kind,
        ParametersJson = "{}",
        Severity = IssueSeverity.Warning,
        Lifecycle = AlertLifecycle.Condition,
        Message = "m",
        Active = true,
        State = AlertState.Open,
        Occurrence = 1,
        OccurrenceCount = 1,
        FirstSeenAtUtc = Moment,
        LastSeenAtUtc = Moment,
        AttentionEpoch = 1,
        AttentionSinceUtc = Moment,
    };
}
