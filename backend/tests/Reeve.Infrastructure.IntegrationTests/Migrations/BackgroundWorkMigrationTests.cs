using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.IntegrationTests.Changes;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class BackgroundWorkMigrationTests
{
    private const string BeforeMigration = "20261222193647_AddSessionsAndOneTimeTokens";

    [Fact]
    public async Task A_storage_switch_left_open_in_a_removed_status_ends_as_failed_and_the_others_stay()
    {
        await using var db = await AtTheReleaseBeforeAsync(
            nameof(A_storage_switch_left_open_in_a_removed_status_ends_as_failed_and_the_others_stay));
        string[] removed = ["snapshotting", "resnapshotting", "verifying", "cutover"];
        string[] kept = ["pending", "copying", "done", "failed"];
        foreach (var status in removed.Concat(kept))
        {
            await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlRawAsync(
                "INSERT INTO core.object_storage_migration (id, source_backend, target_backend, target_config, status, started_utc) "
                + "VALUES (gen_random_uuid(), {0}, 'fs', '{{}}', {0}, now())",
                status));
        }

        await db.Database.MigrateAsync();

        var rows = await db.ObjectStorageMigrations.AsNoTracking().ToListAsync();
        rows.Where(row => removed.Contains(row.SourceBackend)).Should().HaveCount(removed.Length).And.OnlyContain(row =>
            row.Status == ObjectStorageMigrationStatus.Failed && row.Error != null && row.CompletedUtc != null);
        rows.Where(row => kept.Contains(row.SourceBackend)).Should().HaveCount(kept.Length)
            .And.OnlyContain(row => row.Status == row.SourceBackend && row.Error == null);
    }

    [Fact]
    public async Task The_schema_can_go_back_to_the_release_before_and_forward_again()
    {
        await using var db = await AtTheReleaseBeforeAsync(nameof(The_schema_can_go_back_to_the_release_before_and_forward_again));
        await db.Database.MigrateAsync();
        (await RetentionPoliciesOfWebhookInvocationsAsync(db)).Should().Be(1);

        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration);
        (await RetentionPoliciesOfWebhookInvocationsAsync(db)).Should().Be(0);

        await db.Database.MigrateAsync();
        (await RetentionPoliciesOfWebhookInvocationsAsync(db)).Should().Be(1);
    }

    private static async Task<ReeveDbContext> AtTheReleaseBeforeAsync(string name)
    {
        var db = await TestDbContextFactory.CreateAsync(name, ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration);
        return db;
    }

    private static Task<int> RetentionPoliciesOfWebhookInvocationsAsync(ReeveDbContext db) =>
        db.Database.SqlQuery<int>(
            $"SELECT count(*)::int AS \"Value\" FROM timescaledb_information.jobs WHERE proc_name = 'policy_retention' AND hypertable_name = 'webhook_invocations'")
            .SingleAsync();
}
