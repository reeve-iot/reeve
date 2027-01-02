using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Alerts;

namespace Reeve.Infrastructure.IntegrationTests.Alerts;

[Collection("InfrastructureIntegration")]
public sealed class CollapseStuckAlertsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static readonly Guid Instance = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static async Task<ReeveDbContext> CreateAsync(string test)
    {
        var db = await TestDbContextFactory.CreateAsync($"{test}-{Guid.NewGuid():N}");
        db.PluginInstances.Add(new PluginInstance(Instance, "plugin.test", "Instance", true, Now));
        await db.SaveChangesAsync();
        return db;
    }

    private static CollapseStuckAlerts Alerts(ReeveDbContext db, RecordedEvents events, DeviceModelJob? stuck = null)
    {
        var facts = Substitute.For<ICollapseStuckFacts>();
        facts.ReadAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(new CollapseStuckFacts(Instance, "strip", "Strip", ["Plug A"]));
        facts.ReadStuckJobsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(stuck is null ? [] : [stuck]);
        return new CollapseStuckAlerts(db, facts, new EfAlertRegistry(db), events,
            Substitute.For<IAuditWriter>(), Substitute.For<ISystemAlertBus>(), new TestClock(Now));
    }

    private static async Task<DeviceModelJob> JobAsync(ReeveDbContext db, int attempts)
    {
        var request = new CollapseRequest(Guid.NewGuid(), "strip", [new CollapseReplacement("plug-a", null, null, "strip", 1)], []);
        var job = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Collapse, Guid.NewGuid(), Guid.NewGuid(),
            CollapseWithRehome.WriteRequest(request), null, null, null, Now);
        typeof(DeviceModelJob).GetProperty(nameof(DeviceModelJob.Attempts))!.SetValue(job, attempts);
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return job;
    }

    private static async Task SettleAsync(ReeveDbContext db, Guid jobId, string? error)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await Alerts(db, new RecordedEvents()).SettleAsync([jobId], error, CancellationToken.None);
        await transaction.CommitAsync();
    }

    private static Task<List<AlertRow>> ActiveAsync(ReeveDbContext db) =>
        db.AlertRows.AsNoTracking().Where(row => row.Active && row.Kind == "plugin.issue").ToListAsync();

    [Fact]
    public async Task Only_the_fifth_and_later_attempts_announce_the_job_in_the_transaction_of_its_write()
    {
        await using var db = await CreateAsync("collapse-announce");
        var events = new RecordedEvents();
        var early = await JobAsync(db, 4);
        var late = await JobAsync(db, 5);
        var writes = 0;

        await Alerts(db, events).StoreAsync(early, "boom", () => Task.FromResult(writes++), CancellationToken.None);
        await Alerts(db, events).StoreAsync(late, "boom", () => Task.FromResult(writes++), CancellationToken.None);

        writes.Should().Be(2);
        var happened = events.Of<CollapseJobChanged>().Should().ContainSingle().Subject;
        happened.JobId.Should().Be(late.Id);
        happened.LastError.Should().Be("boom");
    }

    [Fact]
    public async Task A_stuck_collapse_keeps_its_error_until_the_job_ends_and_another_job_is_left_alone()
    {
        await using var db = await CreateAsync("collapse-stuck");
        var job = await JobAsync(db, 5);
        var other = await JobAsync(db, 5);

        await SettleAsync(db, job.Id, "sources changed");
        await SettleAsync(db, job.Id, null);
        await SettleAsync(db, other.Id, "other trouble");

        var open = await ActiveAsync(db);
        open.Should().HaveCount(2);
        open.Should().ContainSingle(row => row.Message.Contains("sources changed") && row.Message.Contains("'Strip'"));

        await db.DeviceModelJobs.Where(row => row.Id == job.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.State, DeviceModelJobStates.Done));
        await SettleAsync(db, job.Id, null);
        await SettleAsync(db, job.Id, null);

        (await ActiveAsync(db)).Should().ContainSingle().Which.Message.Should().Contain("other trouble");
    }

    [Fact]
    public async Task The_pass_raises_for_a_job_past_the_threshold_that_never_reported_a_failure()
    {
        await using var db = await CreateAsync("collapse-pass");
        var job = await JobAsync(db, 6);

        await Alerts(db, new RecordedEvents(), job).ReconcileAsync(CancellationToken.None);

        (await ActiveAsync(db)).Should().ContainSingle().Which.Message.Should().Contain("none recorded");
    }
}
