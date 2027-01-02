using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.IntegrationTests.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class ReplaceModelScanJobsWithEventsMigrationTests
{
    private const string BeforeMigration = "20270102015002_StoreExpressionDeviceIds";

    private static readonly DateTimeOffset Created = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Every_open_scan_job_becomes_the_change_it_stood_for_and_the_other_jobs_stay()
    {
        await using var db = await PreviousAsync(nameof(Every_open_scan_job_becomes_the_change_it_stood_for_and_the_other_jobs_stay));
        var structural = Guid.NewGuid();
        var keyed = Guid.NewGuid();
        var whole = Guid.NewGuid();
        var emptied = Guid.NewGuid();
        var settled = Guid.NewGuid();
        var finished = Guid.NewGuid();
        var collapsing = Guid.NewGuid();
        var modelEvent = Guid.NewGuid();
        await AddJobAsync(db, "revalidate", "running", structural, modelEvent, null);
        await AddJobAsync(db, "revalidate", "queued", keyed, null, ["light.isOn", "light.level"]);
        await AddJobAsync(db, "revalidate", "queued", whole, null, null);
        await AddJobAsync(db, "revalidate", "queued", emptied, null, []);
        await AddJobAsync(db, "settle", "queued", settled, null, null);
        await AddJobAsync(db, "revalidate", "done", finished, Guid.NewGuid(), null);
        await AddJobAsync(db, "settle", "failed", finished, null, null);
        await AddJobAsync(db, "collapse", "queued", collapsing, null, null);

        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();

        var changes = await ModelChangeRows.OfAsync(db);
        changes.Should().HaveCount(5);
        changes.Single(change => change.DeviceId == structural).Cause.Should().Be(new ModelChangeCause.Structural(modelEvent));
        changes.Single(change => change.DeviceId == keyed).Cause.Should().BeOfType<ModelChangeCause.Passthrough>()
            .Which.ChangedKeys.Should().Equal("light.isOn", "light.level");
        changes.Where(change => change.DeviceId == whole || change.DeviceId == emptied).Select(change => change.Cause)
            .Should().HaveCount(2).And.OnlyContain(cause => cause == new ModelChangeCause.Passthrough(null));
        changes.Single(change => change.DeviceId == settled).Cause.Should().Be(new ModelChangeCause.Settle());
        (await db.DeviceModelJobs.AsNoTracking().Select(job => job.DeviceId).ToListAsync(TestContext.Current.CancellationToken))
            .Should().Equal(collapsing);
    }

    private static Task AddJobAsync(ReeveDbContext db, string kind, string state, Guid device, Guid? modelEvent, string[]? changedKeys) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.device_model_jobs (id, kind, device_id, options, model_event_id, changed_keys, state, attempts, created_at, updated_at)
            VALUES ({Guid.NewGuid()}, {kind}, {device}, {"{}"}::jsonb, {modelEvent}, {changedKeys}, {state}, 0, {Created}, {Created})
            """, TestContext.Current.CancellationToken);

    private async Task<ReeveDbContext> PreviousAsync(string database)
    {
        var db = await TestDbContextFactory.CreateAsync(database, ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>()
            .MigrateAsync(BeforeMigration, TestContext.Current.CancellationToken);
        return db;
    }
}
