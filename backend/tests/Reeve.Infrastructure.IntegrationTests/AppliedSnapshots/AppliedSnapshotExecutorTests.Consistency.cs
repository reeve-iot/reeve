using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.AppliedSnapshots;

public sealed partial class AppliedSnapshotExecutorTests
{
    public enum Releaser
    {
        ReusedId,
        NewId,
        Draining
    }

    public enum ReleasePoint
    {
        BeforeTheHeadRead,
        BetweenTheHeadAndTheRosterRead,
        AfterTheRosterBeforeTheJudge,
        BetweenTheJudgeAndTheActivation
    }

    public static IEnumerable<object[]> Interleavings() =>
        from shape in Enum.GetValues<Releaser>()
        from point in Enum.GetValues<ReleasePoint>()
        select new object[] { shape, point };

    private static ReplicaRoster Compose(string[] running, string[] leaseLive, params (string Replica, ReplicaStatusReport Report)[] reports) =>
        ReplicaRoster.Compose(
            "r1", true, [], running.Select(id => new ReplicaMember(id, "8.13.0", DateTimeOffset.UnixEpoch)).ToArray(),
            reports.ToDictionary(item => item.Replica, item => item.Report), DateTimeOffset.UnixEpoch, TimeSpan.FromHours(1),
            leaseLive: leaseLive.ToHashSet(StringComparer.Ordinal));

    private static (ReplicaRoster Before, ReplicaRoster After) ShapesOf(Releaser shape, AppliedSnapshotCandidate declared)
    {
        var r1 = ("r1", Report("r1", [Declares(declared.Sha)]));
        var oldR2 = ("r2", Report("r2", [Declares(declared.Sha)]));
        return shape switch
        {
            Releaser.ReusedId => (Compose(["r1", "r2"], ["r1", "r2"], r1, oldR2), Compose(["r1", "r2"], ["r1", "r2"], r1)),
            Releaser.NewId => (Compose(["r1"], ["r1"], r1), Compose(["r1", "r2"], ["r1", "r2"], r1)),
            _ => (Compose(["r1"], ["r1"], r1), Compose(["r1"], ["r1", "r2"], r1)),
        };
    }

    private sealed class ReleasingRoster(
        AppliedSnapshotExecutorTests test, string database, ReplicaRoster before, ReplicaRoster after, int releaseOnRead = 0, bool readSeesRelease = false)
        : IReplicaRosterReader
    {
        private int reads;
        private volatile bool released;

        public bool Released => released;

        public async Task ReleaseAsync()
        {
            if (released) return;
            await using var other = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);
            await new AppliedSnapshotUnmanager(test.world.UnmanageTargets((_, _, _) => Task.CompletedTask), test.time)
                .RunAsync(other, test.changeLog, "r2", CancellationToken.None);
            released = true;
        }

        public async Task<ReplicaRoster> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref reads) != releaseOnRead) return released ? after : before;
            if (readSeesRelease)
            {
                await ReleaseAsync();
                return after;
            }

            var seen = before;
            await ReleaseAsync();
            return seen;
        }
    }

    [Theory]
    [MemberData(nameof(Interleavings))]
    public async Task A_release_at_any_point_of_the_pass_is_never_overwritten_while_its_releaser_lives(Releaser shape, ReleasePoint point)
    {
        var rig = await StartAsync($"{nameof(A_release_at_any_point_of_the_pass_is_never_overwritten_while_its_releaser_lives)}_{shape}_{point}");
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var y = await world.CandidateAsync(("Name", "y"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)])), ("r2", Report("r2", [Declares(x.Sha)]))), new FakeExecution(Feature, x))
            .RunAsync(owner, StoreOn(db), CancellationToken.None);
        (await ReadAsync(rig.Database)).Head!.ActiveSha.Should().Be(x.Sha);

        var declared = point == ReleasePoint.BeforeTheHeadRead ? x : y;
        var (before, after) = ShapesOf(shape, declared);
        var roster = point switch
        {
            ReleasePoint.BeforeTheHeadRead => new ReleasingRoster(this, rig.Database, before, after, releaseOnRead: 1),
            ReleasePoint.BetweenTheHeadAndTheRosterRead => new ReleasingRoster(this, rig.Database, before, after, releaseOnRead: 2, readSeesRelease: true),
            _ => new ReleasingRoster(this, rig.Database, before, after),
        };
        var execution = new FakeExecution(Feature, declared)
        {
            OnCandidateRead = point == ReleasePoint.AfterTheRosterBeforeTheJudge ? () => Task.Run(roster.ReleaseAsync).GetAwaiter().GetResult() : null,
            OnJudge = point == ReleasePoint.BetweenTheJudgeAndTheActivation ? roster.ReleaseAsync : null,
        };

        await PassOver(roster, execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        roster.Released.Should().BeTrue();
        var first = await ReadAsync(rig.Database);
        first.Versions.Should().Be(1, "the release of a replica that is alive is never overwritten");
        first.Head!.ActiveVersion.Should().BeNull();
        first.Head.ReleasedBy.Should().Be("r2");
        execution.EffectsRun.Should().Be(0);
        if (point is ReleasePoint.AfterTheRosterBeforeTheJudge or ReleasePoint.BetweenTheJudgeAndTheActivation)
            execution.JudgeCalls.Should().Be(1, "the fleet agreed on the view, so only the compare-and-set stopped the activation");

        await PassOver(ReaderOf(after), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var next = await ReadAsync(rig.Database);
        next.Versions.Should().Be(1, "the next pass reads the releaser's join and still blocks");
        next.Head!.ActiveVersion.Should().BeNull();
        next.Head.ReleasedBy.Should().Be("r2");
    }

    private static IReplicaRosterReader ReaderOf(ReplicaRoster roster)
    {
        var reader = Substitute.For<IReplicaRosterReader>();
        reader.ReadAsync(Arg.Any<CancellationToken>()).Returns(roster);
        return reader;
    }

    [Fact]
    public async Task A_replica_that_dies_and_boots_again_under_its_id_without_the_section_releases_again_with_no_reactivation_between()
    {
        var (rig, x, owner) = await ReleasedByAsync(nameof(A_replica_that_dies_and_boots_again_under_its_id_without_the_section_releases_again_with_no_reactivation_between), "r2");
        await using var db = rig.Db;
        var execution = new FakeExecution(Feature, x);
        var declares = ("r1", Report("r1", [Declares(x.Sha)]));
        await PassOver(ReaderOf(Compose(["r1"], ["r1", "r2"], declares)), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);
        (await ReadAsync(rig.Database)).Versions.Should().Be(1, "r2 is alive and not in the roster, so the release holds");

        await PassOver(ReaderOf(Compose(["r1"], ["r1"], declares)), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);
        (await ReadAsync(rig.Database)).Versions.Should().Be(2, "r2 died, so the accepted cost is one reactivation");

        await new AppliedSnapshotUnmanager(world.UnmanageTargets((_, _, _) => Task.CompletedTask), time).RunAsync(rig.Db, changeLog, "r2", CancellationToken.None);
        await PassOver(ReaderOf(Compose(["r1", "r2"], ["r1", "r2"], declares)), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(2, "the new process of r2 runs without the section and has no report, so it blocks");
        head!.ActiveVersion.Should().BeNull();
        head.ReleasedBy.Should().Be("r2");
        head.PendingReason.Should().Contain("r2").And.Contain("no status report yet");
    }

    [Fact]
    public async Task A_releaser_blocks_through_report_lag_until_it_declares_again()
    {
        var (rig, x, owner) = await ReleasedByAsync(nameof(A_releaser_blocks_through_report_lag_until_it_declares_again), "r2");
        await using var db = rig.Db;
        var execution = new FakeExecution(Feature, x);
        var declares = ("r1", Report("r1", [Declares(x.Sha)]));

        await PassOver(ReaderOf(Compose(["r1", "r2"], ["r1", "r2"], declares)), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);
        var noReport = await ReadAsync(rig.Database);
        noReport.Versions.Should().Be(1);
        noReport.Head!.PendingReason.Should().Contain("r2").And.Contain("has no status report yet");

        await PassOver(ReaderOf(Compose(["r1", "r2"], ["r1", "r2"], declares, ("r2", Report("r2", [])))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);
        var noDeclaration = await ReadAsync(rig.Database);
        noDeclaration.Versions.Should().Be(1);
        noDeclaration.Head!.PendingReason.Should().Contain("r2").And.Contain("does not declare");

        await PassOver(ReaderOf(Compose(["r1", "r2"], ["r1", "r2"], declares, ("r2", Report("r2", [Declares(x.Sha)])))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);
        var declaring = await ReadAsync(rig.Database);
        declaring.Versions.Should().Be(2, "the operator restored the section, and the releaser declares it again");
        declaring.Head!.ActiveVersion.Should().Be(2);
        declaring.Head.ReleasedBy.Should().BeNull();
    }

    [Fact]
    public async Task An_owner_that_loses_the_unit_during_the_judge_activates_nothing_and_the_new_owner_activates_once()
    {
        var rig = await StartAsync(nameof(An_owner_that_loses_the_unit_during_the_judge_activates_nothing_and_the_new_owner_activates_once));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var y = await world.CandidateAsync(("Name", "y"));
        var first = await rig.Tenures.TakeOverAsync("r1");
        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), new FakeExecution(Feature, x)).RunAsync(first, StoreOn(db), CancellationToken.None);
        Tenure? second = null;
        var judging = new FakeExecution(Feature, y) { OnJudge = async () => second = await rig.Tenures.TakeOverAsync("r2") };

        var stale = () => PassOver(Roster(("r1", Report("r1", [Declares(y.Sha)]))), judging).RunAsync(first, StoreOn(db), CancellationToken.None);

        await stale.Should().ThrowAsync<OwnershipLostException>();
        var untouched = await ReadAsync(rig.Database);
        untouched.Versions.Should().Be(1, "the owner that lost the unit during the judge writes nothing");
        untouched.Head!.ActiveSha.Should().Be(x.Sha);

        var next = new FakeExecution(Feature, y);
        await using var freshDb = await TestDbContextFactory.CreateAsync(rig.Database, ensureFresh: false);
        await PassOver(Roster(("r1", Report("r1", [Declares(y.Sha)]))), next).RunAsync(second!, StoreOn(freshDb), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(2, "the new owner activates the declaration exactly once");
        head!.ActiveSha.Should().Be(y.Sha);
        next.EffectsRun.Should().Be(1);
    }

    [Fact]
    public async Task Each_feature_is_decided_on_a_roster_read_after_its_own_head()
    {
        var rig = await StartAsync(nameof(Each_feature_is_decided_on_a_roster_read_after_its_own_head));
        await using var db = rig.Db;
        var like = await world.CandidateAsync(("Name", "a"));
        var alpha = OfFeature("feature-alpha", 'a', like);
        var beta = OfFeature("feature-beta", 'b', like);
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var first = await Roster(("r1", Report("r1", [DeclaresFeature(alpha), DeclaresFeature(beta)]))).ReadAsync(CancellationToken.None);
        var later = await Roster(("r1", Report("r1", [])), ("r2", Report("r2", [DeclaresFeature(beta)]))).ReadAsync(CancellationToken.None);
        var changing = Substitute.For<IReplicaRosterReader>();
        changing.ReadAsync(Arg.Any<CancellationToken>()).Returns(first, later);
        var judged = new FakeExecution(beta.Feature, beta);

        await PassOver(changing, new FakeExecution(alpha.Feature, alpha), judged).RunAsync(owner, StoreOn(db), CancellationToken.None);

        (await HeadOfAsync(rig.Database, alpha.Feature)).Should().BeNull("the roster read for alpha no longer shows a declaration, so nothing waits");
        var betaHead = await HeadOfAsync(rig.Database, beta.Feature);
        betaHead.Should().NotBeNull("the pass reached its decision for beta");
        betaHead!.ActiveSha.Should().BeNull();
        betaHead.PendingSha.Should().Be(beta.Sha);
        betaHead.PendingReason.Should().Contain("r1").And.Contain("does not declare");
        judged.JudgeCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_release_of_a_later_feature_that_lands_while_an_earlier_one_is_judged_is_not_overwritten()
    {
        var rig = await StartAsync(nameof(A_release_of_a_later_feature_that_lands_while_an_earlier_one_is_judged_is_not_overwritten));
        await using var db = rig.Db;
        var like = await world.CandidateAsync(("Name", "a"));
        var alpha = OfFeature("feature-alpha", 'a', like);
        var beta = OfFeature("feature-beta", 'b', like);
        var owner = await rig.Tenures.TakeOverAsync("r1");
        await PassOver(
            Roster(("r1", Report("r1", [DeclaresFeature(beta)])), ("r2", Report("r2", [DeclaresFeature(beta)]))), new FakeExecution(beta.Feature, beta))
            .RunAsync(owner, StoreOn(db), CancellationToken.None);
        (await HeadOfAsync(rig.Database, beta.Feature))!.ActiveSha.Should().Be(beta.Sha);
        var both = new[] { DeclaresFeature(alpha), DeclaresFeature(beta) };
        var before = Compose(["r1", "r2"], ["r1", "r2"], ("r1", Report("r1", both)), ("r2", Report("r2", both)));
        var after = Compose(["r1", "r2"], ["r1", "r2"], ("r1", Report("r1", both)));
        var released = false;
        var reader = Substitute.For<IReplicaRosterReader>();
        reader.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(released ? after : before));
        var alphaJudge = new FakeExecution(alpha.Feature, alpha)
        {
            OnJudge = async () =>
            {
                await using var other = await TestDbContextFactory.CreateAsync(rig.Database, ensureFresh: false);
                await other.Database.ExecuteSqlAsync(
                    $"UPDATE core.applied_snapshot_heads SET active_version = NULL, released_by = 'r2', released_at_utc = {time.GetUtcNow()} WHERE feature = {beta.Feature}");
                released = true;
            }
        };
        var betaJudge = new FakeExecution(beta.Feature, beta);

        await PassOver(reader, alphaJudge, betaJudge).RunAsync(owner, StoreOn(db), CancellationToken.None);

        alphaJudge.JudgeCalls.Should().Be(1);
        (await HeadOfAsync(rig.Database, alpha.Feature))!.ActiveSha.Should().Be(alpha.Sha);
        var betaHead = (await HeadOfAsync(rig.Database, beta.Feature))!;
        betaHead.ActiveVersion.Should().BeNull("beta is decided on a roster read after the release, which shows r2 without a report");
        betaHead.ReleasedBy.Should().Be("r2");
        betaHead.PendingReason.Should().Contain("r2").And.Contain("has no status report yet");
        betaJudge.JudgeCalls.Should().Be(0);
        await using var verify = await TestDbContextFactory.CreateAsync(rig.Database, ensureFresh: false);
        (await StoreOn(verify).ListVersionsAsync(beta.Feature)).Should().ContainSingle();
    }

    private sealed class ReloadingExecution(AppliedSnapshotCandidate first, AppliedSnapshotCandidate reloaded) : IAppliedSnapshotExecution
    {
        private int reads;

        public string Feature => AppliedSnapshotTestFeature.Key;

        public AppliedSnapshotCandidate? Judged { get; private set; }

        public AppliedSnapshotCandidate? Candidate => Interlocked.Increment(ref reads) == 1 ? first : reloaded;

        public Task<AppliedSnapshotVerdict> JudgeAsync(AppliedSnapshotCandidate candidate, CancellationToken cancellationToken)
        {
            Judged = candidate;
            return Task.FromResult(AppliedSnapshotVerdict.Applicable);
        }

        public Task RunEffectsAsync(AppliedSnapshotVersionRecord activated, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task The_document_that_is_activated_is_the_one_that_was_judged()
    {
        var rig = await StartAsync(nameof(The_document_that_is_activated_is_the_one_that_was_judged));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var z = await world.CandidateAsync(("Name", "z"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var execution = new ReloadingExecution(x, z);

        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(1);
        head!.ActiveSha.Should().Be(execution.Judged!.Sha, "the activated document is the judged one");
    }

    [Fact]
    public async Task Effects_of_a_version_that_was_released_between_its_activation_and_its_effects_do_not_run()
    {
        var rig = await StartAsync(nameof(Effects_of_a_version_that_was_released_between_its_activation_and_its_effects_do_not_run));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var execution = new FakeExecution(Feature, x);
        var released = false;
        Task Release() => released
            ? Task.CompletedTask
            : ReleaseOnceAsync();
        async Task ReleaseOnceAsync()
        {
            released = true;
            await using var other = await TestDbContextFactory.CreateAsync(rig.Database, ensureFresh: false);
            await new AppliedSnapshotUnmanager(world.UnmanageTargets((_, _, _) => Task.CompletedTask), time).RunAsync(other, changeLog, "r2", CancellationToken.None);
        }

        await PassOverWithHook(Roster(("r1", Report("r1", [Declares(x.Sha)]))), Release, execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(1);
        head!.ActiveVersion.Should().BeNull("the version was released right after its activation");
        execution.EffectsRun.Should().Be(0, "the effects of a version that is no longer active are not run");
        head.EffectsDoneVersion.Should().BeNull();
    }

    [Fact]
    public async Task A_replica_that_lost_the_unit_raises_and_clears_no_alert_from_the_heads_it_reads()
    {
        var rig = await StartAsync(nameof(A_replica_that_lost_the_unit_raises_and_clears_no_alert_from_the_heads_it_reads));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var roster = Roster(("r1", Report("r1", [Declares(x.Sha)])));
        await PassOver(roster, new FakeExecution(Feature, x)).RunAsync(owner, StoreOn(db), CancellationToken.None);
        var failingSince = time.GetUtcNow().AddHours(-1);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE core.applied_snapshot_heads SET effects_error = 'boom', effects_failing_since_utc = {failingSince} WHERE feature = {Feature}");
        var alerts = Substitute.For<IAlertRegistry>();
        var open = Substitute.For<IOpenAlertReader>();
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);
        var services = new ServiceCollection().AddSingleton(db).AddSingleton(changeLog).AddSingleton(alerts).AddSingleton(open).BuildServiceProvider();
        var executor = new AppliedSnapshotExecutor(
            services.GetRequiredService<IServiceScopeFactory>(), [new FakeExecution(Feature, x)], roster, new AppliedSnapshotSignal(), time, NullLoggerFactory.Instance);
        owner.Stop();

        var run = () => executor.RunOnceAsync(owner, CancellationToken.None);

        await run.Should().ThrowAsync<OwnershipLostException>("an owner that no longer owns the unit ends its pass before it touches an alert");
        await alerts.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default, default);
        await alerts.DidNotReceiveWithAnyArgs().ClearAsync(default!, default, default);
    }
}
