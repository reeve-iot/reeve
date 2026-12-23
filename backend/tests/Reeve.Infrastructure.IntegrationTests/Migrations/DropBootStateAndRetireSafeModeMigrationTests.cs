using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class DropBootStateAndRetireSafeModeMigrationTests
{
    private const string BeforeMigration = "20261220233140_AddPluginPoolReplicas";
    private static readonly DateTimeOffset Moment = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Both_boot_state_tables_go_and_only_open_alerts_of_the_retired_kinds_are_resolved()
    {
        await using var db = await DatabaseBeforeAsync(nameof(Both_boot_state_tables_go_and_only_open_alerts_of_the_retired_kinds_are_resolved));
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE bootstrap.replica_boot_state (replica_id text PRIMARY KEY)");
        AlertRow[] retired =
        [
            Row("cluster.safe_mode"), Row("cluster.start_refused"), Row("cluster.boot_failing"), Row("cluster.replica_id_conflict"),
        ];
        var kept = Row("automation.trigger_unarmed");
        db.Set<AlertRow>().AddRange([.. retired, kept]);
        await db.SaveChangesAsync();

        await db.Database.MigrateAsync();

        (await TextAsync(db, "SELECT to_regclass('bootstrap.boot_state')::text AS \"Value\"")).Should().BeNull();
        (await TextAsync(db, "SELECT to_regclass('bootstrap.replica_boot_state')::text AS \"Value\"")).Should().BeNull();
        db.ChangeTracker.Clear();
        var rows = await db.Set<AlertRow>().AsNoTracking().ToDictionaryAsync(row => row.Id);
        retired.Select(row => rows[row.Id]).Should().OnlyContain(
            row => row.State == AlertState.Resolved && !row.Active && row.ResolvedAtUtc != null);
        rows[kept.Id].State.Should().Be(AlertState.Open);
        rows[kept.Id].Active.Should().BeTrue();
    }

    [Theory]
    [InlineData(null, "1.6.0-0")]
    [InlineData("1.5.0-0", "1.6.0-0")]
    [InlineData("1.6.2", "1.6.2")]
    public async Task The_version_floor_of_the_cluster_ends_in_this_release_line(string? before, string after)
    {
        await using var db = await DatabaseBeforeAsync($"{nameof(The_version_floor_of_the_cluster_ends_in_this_release_line)}_{before}");
        await MigrateClusterSchemaAsync(db.Database.GetConnectionString()!);
        await db.Database.ExecuteSqlAsync($"UPDATE reeve_cluster.cluster SET version_floor = {before}");

        await db.Database.MigrateAsync();

        (await TextAsync(db, "SELECT version_floor AS \"Value\" FROM reeve_cluster.cluster")).Should().Be(after);
    }

    [Fact]
    public async Task A_database_without_the_cluster_schema_and_the_table_per_replica_migrates()
    {
        await using var db = await DatabaseBeforeAsync(nameof(A_database_without_the_cluster_schema_and_the_table_per_replica_migrates));

        await db.Database.MigrateAsync();

        (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        (await TextAsync(db, "SELECT to_regclass('reeve_cluster.cluster')::text AS \"Value\"")).Should().BeNull();
    }

    private static async Task<ReeveDbContext> DatabaseBeforeAsync(string name)
    {
        var db = await TestDbContextFactory.CreateAsync(name, ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration);
        return db;
    }

    private static async Task MigrateClusterSchemaAsync(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddReeveClusterMigrations(options => options.ConnectionString = connectionString);
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IClusterMigrationRunner>().MigrateAsync();
    }

    private static Task<string?> TextAsync(ReeveDbContext db, string sql) =>
        db.Database.SqlQueryRaw<string?>(sql).SingleAsync();

    private static AlertRow Row(string kind) => new()
    {
        Id = Guid.NewGuid(),
        Fingerprint = kind,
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
