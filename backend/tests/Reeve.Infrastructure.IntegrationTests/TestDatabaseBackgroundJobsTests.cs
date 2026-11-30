using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class TestDatabaseBackgroundJobsTests
{
    [Fact]
    public async Task A_database_copied_from_the_template_has_the_jobs_registered_but_none_scheduled()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_database_copied_from_the_template_has_the_jobs_registered_but_none_scheduled));

        (await CountAsync(db, "SELECT count(*)::bigint AS \"Value\" FROM timescaledb_information.jobs WHERE proc_name = 'policy_retention'")).Should().BeGreaterThan(0, "the policy a test may run by hand must still exist");
        (await CountAsync(db, ScheduledJobs)).Should().Be(0);
    }

    [Fact]
    public async Task A_database_the_test_migrates_itself_has_no_job_scheduled()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_database_the_test_migrates_itself_has_no_job_scheduled), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(db);

        (await CountAsync(db, ScheduledJobs)).Should().Be(0);
    }

    [Fact]
    public async Task A_policy_runs_when_the_test_asks_for_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_policy_runs_when_the_test_asks_for_it));

        var jobId = await db.Database
            .SqlQueryRaw<int>("SELECT job_id AS \"Value\" FROM timescaledb_information.jobs WHERE proc_name = 'policy_retention' AND hypertable_name = 'device_telemetry'")
            .SingleAsync();

        var run = async () => await db.Database.ExecuteSqlAsync($"CALL run_job({jobId});");

        await run.Should().NotThrowAsync("an unscheduled job is still runnable by hand");
    }

    private const string ScheduledJobs = "SELECT count(*)::bigint AS \"Value\" FROM timescaledb_information.jobs WHERE scheduled";

    private static async Task<long> CountAsync(ReeveDbContext db, string sql) =>
        await db.Database.SqlQueryRaw<long>(sql).SingleAsync();
}
