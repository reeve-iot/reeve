using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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

    private static async Task<ReeveDbContext> CreateAsync(string test, bool exact = false)
    {
        var db = await TestDbContextFactory.CreateAsync(exact ? test : $"{test}-{Guid.NewGuid():N}");
        db.PluginInstances.Add(new PluginInstance(Instance, "plugin.test", "Instance", true, Now));
        await db.SaveChangesAsync();
        return db;
    }

    private static readonly CollapseStuckFacts Facts = new(Instance, "strip", "Strip", ["Plug A"]);

    private static CollapseStuckAlerts Alerts(ReeveDbContext db, IBusinessEvents events, DeviceModelJob? stuck = null,
        IAuditWriter? audit = null, ISystemAlertBus? bus = null, CollapseStuckFacts? facts = null, bool sourceGone = false)
    {
        var read = Substitute.For<ICollapseStuckFacts>();
        read.ReadAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(sourceGone ? null : facts ?? Facts);
        read.ReadStuckJobsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(stuck is null ? [] : [stuck]);
        return new CollapseStuckAlerts(db, read, new EfAlertRegistry(db), events,
            audit ?? Substitute.For<IAuditWriter>(), bus ?? Substitute.For<ISystemAlertBus>(), new TestClock(Now));
    }

    private static List<string> Audited(IAuditWriter audit) =>
        audit.ReceivedCalls().Select(call => ((Reeve.Application.Auditing.AuditEntry)call.GetArguments()[0]!).Action).ToList();

    private sealed class Committed : IEventContext
    {
        private readonly List<Func<CancellationToken, Task>> work = [];

        public ReeveDbContext Database => throw new NotSupportedException();

        public void AfterCommit(Func<CancellationToken, Task> after) => work.Add(after);

        public async Task RunAsync()
        {
            foreach (var after in work)
                await after(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_raise_and_a_clear_are_audited_and_the_bus_hears_of_the_raise_after_the_commit()
    {
        await using var db = await CreateAsync("collapse-audit");
        var job = await JobAsync(db, 5);
        var audit = Substitute.For<IAuditWriter>();
        var bus = Substitute.For<ISystemAlertBus>();
        var context = new Committed();

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await ((IFollow<CollapseJobChanged>)Alerts(db, new RecordedEvents(), audit: audit, bus: bus))
                .HandleAsync(new CollapseJobChanged(job.Id, "sources changed"), context, CancellationToken.None);
            await transaction.CommitAsync();
        }

        bus.ReceivedCalls().Should().BeEmpty();
        await context.RunAsync();
        await bus.Received(1).PublishAsync(
            Arg.Is<RepairsIssueRaisedEvent>(raised => raised.Message.Contains("sources changed")), Arg.Any<CancellationToken>());

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await Alerts(db, new RecordedEvents(), audit: audit, sourceGone: true).SettleAsync([job.Id], null, CancellationToken.None);
            await transaction.CommitAsync();
        }

        (await ActiveAsync(db)).Should().BeEmpty("the source the job reported from is gone");
        Audited(audit).Should().Equal("repairs.issue.raised", "repairs.issue.cleared");
    }

    [Fact]
    public async Task A_collapse_that_fails_after_it_staged_rows_stores_only_its_outcome_and_its_event()
    {
        var name = $"collapse-runner-{Guid.NewGuid():N}";
        await using var db = await CreateAsync(name, exact: true);
        var job = await JobAsync(db, 4);
        var database = TestDbContextFactory.ConnectionStringForTestDatabase(name);
        var events = new RecordedEvents();
        var staged = Guid.NewGuid();
        var services = new ServiceCollection();
        services.AddScoped(_ => new ReeveDbContext(TestContextOptions.Plain(database).Options));
        services.AddScoped<IDeviceModelJobStore>(provider => new EfDeviceModelJobStore(
            provider.GetRequiredService<ReeveDbContext>(), Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System));
        services.AddScoped<ICollapseStuckAlerts>(provider => Alerts(provider.GetRequiredService<ReeveDbContext>(), events));
        services.AddScoped<IDeviceModelCollapseHandler>(provider =>
        {
            var handler = Substitute.For<IDeviceModelCollapseHandler>();
            handler.HandleAsync(Arg.Any<DeviceModelJob>(), Arg.Any<CancellationToken>()).Returns<Task<Guid?>>(_ =>
            {
                provider.GetRequiredService<ReeveDbContext>().PluginInstances
                    .Add(new PluginInstance(staged, "plugin.test", "Staged", true, Now));
                throw new InvalidOperationException("sources changed");
            });
            return handler;
        });
        await using var provider = services.BuildServiceProvider();
        var runner = new DeviceModelJobRunner(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<DeviceModelJobRunner>.Instance);

        await runner.DrainAsync([DeviceModelJobKinds.Collapse], CancellationToken.None);

        db.ChangeTracker.Clear();
        (await db.PluginInstances.AsNoTracking().AnyAsync(instance => instance.Id == staged)).Should().BeFalse();
        var stored = await db.DeviceModelJobs.AsNoTracking().SingleAsync(row => row.Id == job.Id);
        stored.State.Should().Be(DeviceModelJobStates.Queued);
        stored.Attempts.Should().Be(5);
        stored.NextAttemptAtUtc.Should().NotBeNull();
        var happened = events.Of<CollapseJobChanged>().Should().ContainSingle().Subject;
        happened.Should().Be(new CollapseJobChanged(job.Id, "sources changed"));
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
