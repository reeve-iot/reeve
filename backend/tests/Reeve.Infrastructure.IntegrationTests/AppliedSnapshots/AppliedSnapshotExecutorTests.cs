using System.Text.Json.Nodes;
using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.AppliedSnapshots;

[Collection("InfrastructureIntegration")]
public sealed partial class AppliedSnapshotExecutorTests : IDisposable
{
    private const string Feature = AppliedSnapshotTestFeature.Key;

    private readonly AppliedSnapshotWorld world = new();
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 11, 12, 8, 0, 0, TimeSpan.Zero));
    private readonly IChangeLog changeLog = Substitute.For<IChangeLog>();

    public void Dispose() => world.Dispose();

    private sealed class Rig(ReeveDbContext db, TenureDatabase tenures, string database)
    {
        public ReeveDbContext Db { get; } = db;

        public TenureDatabase Tenures { get; } = tenures;

        public string Database { get; } = database;
    }

    private static async Task<Rig> StartAsync(string name)
    {
        var db = await TestDbContextFactory.CreateAsync(name);
        var tenures = await TenureDatabase.CreateAsync(db.Database.GetConnectionString()!, AppliedSnapshotExecutor.Key);
        return new Rig(db, tenures, name);
    }

    private static ReplicaStatusReport Report(string replica, IReadOnlyList<DeclaredSnapshotStatus>? declared) => new(
        replica, "8.13.0", DateTimeOffset.UnixEpoch, false, null, true, [], [], true, [], null, null, DateTimeOffset.UnixEpoch, [], null, null, null, declared);

    private static DeclaredSnapshotStatus Declares(string? sha, string? error = null, params UnresolvedSnapshotReference[] unresolved) =>
        new(Feature, sha, error, unresolved);

    private static IReplicaRosterReader Roster(params (string Replica, ReplicaStatusReport? Report)[] replicas)
    {
        var roster = ReplicaRoster.Compose(
            replicas[0].Replica, true, [], replicas.Select(item => new ReplicaMember(item.Replica, "8.13.0", DateTimeOffset.UnixEpoch)).ToArray(),
            replicas.Where(item => item.Report is not null).ToDictionary(item => item.Replica, item => item.Report!), DateTimeOffset.UnixEpoch, TimeSpan.FromHours(1));
        var reader = Substitute.For<IReplicaRosterReader>();
        reader.ReadAsync(Arg.Any<CancellationToken>()).Returns(roster);
        return reader;
    }

    private static IReplicaRosterReader RosterWithLeases(string[] leaseLive, params (string Replica, ReplicaStatusReport? Report)[] replicas)
    {
        var roster = ReplicaRoster.Compose(
            replicas[0].Replica, true, [], replicas.Select(item => new ReplicaMember(item.Replica, "8.13.0", DateTimeOffset.UnixEpoch)).ToArray(),
            replicas.Where(item => item.Report is not null).ToDictionary(item => item.Replica, item => item.Report!), DateTimeOffset.UnixEpoch, TimeSpan.FromHours(1),
            leaseLive: leaseLive.ToHashSet(StringComparer.Ordinal));
        var reader = Substitute.For<IReplicaRosterReader>();
        reader.ReadAsync(Arg.Any<CancellationToken>()).Returns(roster);
        return reader;
    }

    private static AppliedSnapshotPass PassOver(IReplicaRosterReader roster, params IAppliedSnapshotExecution[] executions) =>
        new(executions, roster, owner => new DatabaseSnapshotFence(owner).BeginAsync, NullLogger<AppliedSnapshotPass>.Instance);

    private static AppliedSnapshotPass PassOverWithHook(IReplicaRosterReader roster, Func<Task> afterCommit, params IAppliedSnapshotExecution[] executions) =>
        new(executions, roster, owner => new DatabaseSnapshotFence(owner, afterCommit).BeginAsync, NullLogger<AppliedSnapshotPass>.Instance);

    private AppliedSnapshotStore StoreOn(ReeveDbContext db) => new(db, changeLog, time);

    private async Task<(AppliedSnapshotHead? Head, int Versions)> ReadAsync(string database)
    {
        await using var verify = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);
        var store = StoreOn(verify);
        return (await store.ReadHeadAsync(Feature), (await store.ListVersionsAsync(Feature)).Count);
    }

    [Fact]
    public async Task An_agreed_applicable_declaration_is_activated_and_its_effects_run_once()
    {
        var rig = await StartAsync(nameof(An_agreed_applicable_declaration_is_activated_and_its_effects_run_once));
        await using var db = rig.Db;
        var candidate = await world.CandidateAsync(("Name", "a"));
        var execution = new FakeExecution(Feature, candidate);
        var owner = await rig.Tenures.TakeOverAsync("r1");

        await PassOver(Roster(("r1", Report("r1", [Declares(candidate.Sha)])), ("r2", Report("r2", [Declares(candidate.Sha)]))), execution)
            .RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(1);
        head!.ActiveSha.Should().Be(candidate.Sha);
        head.EffectsDoneVersion.Should().Be(1);
        execution.JudgeCalls.Should().Be(1);
        execution.EffectsRun.Should().Be(1);
    }

    [Fact]
    public async Task An_activation_and_a_declaration_that_starts_waiting_or_changes_its_reason_log_one_line_each()
    {
        var rig = await StartAsync(nameof(An_activation_and_a_declaration_that_starts_waiting_or_changes_its_reason_log_one_line_each));
        await using var db = rig.Db;
        var candidate = await world.CandidateAsync(("Name", "a"));
        var roster = Roster(("r1", Report("r1", [Declares(candidate.Sha)])));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var log = new InformationLines();
        var inUse = new FakeExecution(Feature, candidate) { Verdict = AppliedSnapshotVerdict.Pending("provider_in_use", "An instance is bound.") };
        var target = new FakeExecution(Feature, candidate) { Verdict = AppliedSnapshotVerdict.Pending("target_not_configured", "Not configured.") };

        foreach (var execution in new[] { inUse, inUse, target, target, new FakeExecution(Feature, candidate) })
            await new AppliedSnapshotPass([execution], roster, owner => new DatabaseSnapshotFence(owner).BeginAsync, log).RunAsync(owner, StoreOn(db), CancellationToken.None);

        log.Lines.Should().Equal(
            $"The declaration {candidate.Sha} of {Feature} waits: provider_in_use.",
            $"The declaration {candidate.Sha} of {Feature} waits: target_not_configured.",
            $"Activated version 1 of {Feature} (SHA {candidate.Sha}).");
    }

    private sealed class InformationLines : ILogger<AppliedSnapshotPass>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Information) Lines.Add(formatter(state, exception));
        }
    }

    [Fact]
    public async Task A_split_fleet_activates_nothing_and_the_recorded_reason_names_the_replicas_and_their_shas()
    {
        var rig = await StartAsync(nameof(A_split_fleet_activates_nothing_and_the_recorded_reason_names_the_replicas_and_their_shas));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var y = await world.CandidateAsync(("Name", "y"));
        var execution = new FakeExecution(Feature, x);
        var owner = await rig.Tenures.TakeOverAsync("r1");

        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)])), ("r2", Report("r2", [Declares(x.Sha)])), ("r3", Report("r3", [Declares(y.Sha)]))), execution)
            .RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(0);
        head!.ActiveVersion.Should().BeNull();
        head.PendingSha.Should().Be(x.Sha);
        head.PendingCode.Should().Be(AppliedSnapshotPass.FleetNotAgreedCode);
        head.PendingReason.Should().Contain("r1").And.Contain("r2").And.Contain("r3").And.Contain(x.Sha[..12]).And.Contain(y.Sha[..12]);
        execution.JudgeCalls.Should().Be(0, "nothing is judged before the fleet agrees");
    }

    [Theory]
    [InlineData("none", "r2", "no status report")]
    [InlineData("unreported", "r2", "has not reported its declarations")]
    [InlineData("undeclared", "r2", "does not declare")]
    [InlineData("error", "r2", "Limit must be positive")]
    [InlineData("unresolved", "r2", "vault:kv/app#token")]
    public async Task A_replica_that_cannot_agree_blocks_the_activation_and_is_named(string state, string replica, string reason)
    {
        var rig = await StartAsync($"{nameof(A_replica_that_cannot_agree_blocks_the_activation_and_is_named)}_{state}");
        await using var db = rig.Db;
        var candidate = await world.CandidateAsync(("Name", "a"));
        var execution = new FakeExecution(Feature, candidate);
        var owner = await rig.Tenures.TakeOverAsync("r1");
        ReplicaStatusReport? other = state switch
        {
            "none" => null,
            "unreported" => Report("r2", null),
            "undeclared" => Report("r2", []),
            "error" => Report("r2", [Declares(null, "Limit must be positive")]),
            _ => Report("r2", [Declares(candidate.Sha, null, new UnresolvedSnapshotReference("Token", "vault:kv/app#token"))]),
        };

        await PassOver(Roster(("r1", Report("r1", [Declares(candidate.Sha)])), ("r2", other)), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(0);
        head!.PendingReason.Should().Contain(replica).And.Contain(reason);
        execution.JudgeCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_refusing_judge_records_its_code_and_reason_and_creates_no_version()
    {
        var rig = await StartAsync(nameof(A_refusing_judge_records_its_code_and_reason_and_creates_no_version));
        await using var db = rig.Db;
        var candidate = await world.CandidateAsync(("Name", "a"));
        var execution = new FakeExecution(Feature, candidate) { Verdict = AppliedSnapshotVerdict.Pending("provider_in_use", "A workload still runs on the provider.") };
        var owner = await rig.Tenures.TakeOverAsync("r1");

        await PassOver(Roster(("r1", Report("r1", [Declares(candidate.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(0);
        head!.PendingCode.Should().Be("provider_in_use");
        head.PendingReason.Should().Be("A workload still runs on the provider.");
        execution.EffectsRun.Should().Be(0);
    }

    [Fact]
    public async Task A_declaration_that_is_already_active_is_not_judged_again()
    {
        var rig = await StartAsync(nameof(A_declaration_that_is_already_active_is_not_judged_again));
        await using var db = rig.Db;
        var candidate = await world.CandidateAsync(("Name", "a"));
        var execution = new FakeExecution(Feature, candidate);
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var pass = PassOver(Roster(("r1", Report("r1", [Declares(candidate.Sha)]))), execution);

        await pass.RunAsync(owner, StoreOn(db), CancellationToken.None);
        await pass.RunAsync(owner, StoreOn(db), CancellationToken.None);

        execution.JudgeCalls.Should().Be(1);
        execution.EffectsRun.Should().Be(1);
        (await ReadAsync(rig.Database)).Versions.Should().Be(1);
    }

    [Fact]
    public async Task A_crash_between_the_commit_and_the_effects_is_finished_once_by_the_next_owner_with_no_second_version()
    {
        var rig = await StartAsync(nameof(A_crash_between_the_commit_and_the_effects_is_finished_once_by_the_next_owner_with_no_second_version));
        await using var db = rig.Db;
        var candidate = await world.CandidateAsync(("Name", "a"));
        var roster = Roster(("r1", Report("r1", [Declares(candidate.Sha)])));
        var crashing = new FakeExecution(Feature, candidate) { EffectsFail = true };
        var first = await rig.Tenures.TakeOverAsync("r1");

        await PassOver(roster, crashing).RunAsync(first, StoreOn(db), CancellationToken.None);

        var afterCrash = await ReadAsync(rig.Database);
        afterCrash.Versions.Should().Be(1);
        afterCrash.Head!.ActiveVersion.Should().Be(1);
        afterCrash.Head.EffectsDoneVersion.Should().BeNull("the owner died before it recorded the effects");

        var next = await rig.Tenures.TakeOverAsync("r2");
        var recovered = new FakeExecution(Feature, candidate);
        await using var nextDb = await TestDbContextFactory.CreateAsync(rig.Database, ensureFresh: false);
        await PassOver(roster, recovered).RunAsync(next, StoreOn(nextDb), CancellationToken.None);

        var finished = await ReadAsync(rig.Database);
        finished.Versions.Should().Be(1);
        finished.Head!.EffectsDoneVersion.Should().Be(1);
        recovered.EffectsRun.Should().Be(1);
        recovered.JudgeCalls.Should().Be(0, "the version already exists; only its effects are owed");
    }

    [Fact]
    public async Task A_stale_owner_fails_its_fence_and_writes_nothing_while_the_new_owner_activates()
    {
        var rig = await StartAsync(nameof(A_stale_owner_fails_its_fence_and_writes_nothing_while_the_new_owner_activates));
        await using var db = rig.Db;
        var candidate = await world.CandidateAsync(("Name", "a"));
        var roster = Roster(("r1", Report("r1", [Declares(candidate.Sha)])));
        var stale = await rig.Tenures.TakeOverAsync("r1");
        var current = await rig.Tenures.TakeOverAsync("r2");
        var staleExecution = new FakeExecution(Feature, candidate);

        var staleRun = () => PassOver(roster, staleExecution).RunAsync(stale, StoreOn(db), CancellationToken.None);

        await staleRun.Should().ThrowAsync<OwnershipLostException>();
        var untouched = await ReadAsync(rig.Database);
        untouched.Head.Should().BeNull();
        untouched.Versions.Should().Be(0);
        staleExecution.EffectsRun.Should().Be(0);
        await changeLog.DidNotReceiveWithAnyArgs().AppendAsync(default!, default!, default);

        await using var freshDb = await TestDbContextFactory.CreateAsync(rig.Database, ensureFresh: false);
        await PassOver(roster, new FakeExecution(Feature, candidate)).RunAsync(current, StoreOn(freshDb), CancellationToken.None);
        (await ReadAsync(rig.Database)).Versions.Should().Be(1);
    }

    [Fact]
    public async Task A_fleet_split_is_recorded_as_pending_even_when_the_owner_declares_what_is_already_active()
    {
        var rig = await StartAsync(nameof(A_fleet_split_is_recorded_as_pending_even_when_the_owner_declares_what_is_already_active));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var y = await world.CandidateAsync(("Name", "y"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var execution = new FakeExecution(Feature, x);
        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)])), ("r2", Report("r2", [Declares(x.Sha)])), ("r3", Report("r3", [Declares(y.Sha)]))), execution)
            .RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(1);
        head!.ActiveSha.Should().Be(x.Sha);
        head.PendingSha.Should().Be(y.Sha, "the declaration that is not active is the one that waits");
        head.PendingCode.Should().Be(AppliedSnapshotPass.FleetNotAgreedCode);
        head.PendingReason.Should().Contain("r3").And.Contain(y.Sha[..12]);
    }

    private async Task<(Rig Rig, AppliedSnapshotCandidate X, Tenure Owner)> ReleasedByAsync(string name, string replica)
    {
        var rig = await StartAsync(name);
        var x = await world.CandidateAsync(("Name", "x"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var execution = new FakeExecution(Feature, x);
        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)])), (replica, Report(replica, [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(rig.Db), CancellationToken.None);
        await new AppliedSnapshotUnmanager(world.UnmanageTargets((_, _, _) => Task.CompletedTask), time).RunAsync(rig.Db, changeLog, replica, CancellationToken.None);
        (await ReadAsync(rig.Database)).Head!.ActiveVersion.Should().BeNull();
        return (rig, x, owner);
    }

    [Fact]
    public async Task A_released_feature_is_not_reactivated_while_the_replica_that_released_it_is_alive_and_not_in_the_roster()
    {
        var (rig, x, owner) = await ReleasedByAsync(nameof(A_released_feature_is_not_reactivated_while_the_replica_that_released_it_is_alive_and_not_in_the_roster), "r2");
        await using var db = rig.Db;
        var execution = new FakeExecution(Feature, x);

        await PassOver(RosterWithLeases(["r2"], ("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(1, "the replica that no longer declares the feature is alive and has not joined the roster, so it still blocks");
        head!.ActiveVersion.Should().BeNull();
        execution.JudgeCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_released_feature_stays_blocked_by_the_replica_once_it_is_in_the_roster_without_a_declaration()
    {
        var (rig, x, owner) = await ReleasedByAsync(nameof(A_released_feature_stays_blocked_by_the_replica_once_it_is_in_the_roster_without_a_declaration), "r2");
        await using var db = rig.Db;
        var execution = new FakeExecution(Feature, x);

        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)])), ("r2", Report("r2", []))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(1);
        head!.PendingReason.Should().Contain("r2").And.Contain("does not declare");
    }

    [Fact]
    public async Task A_released_feature_is_applied_again_when_the_replica_comes_back_with_the_section()
    {
        var (rig, x, owner) = await ReleasedByAsync(nameof(A_released_feature_is_applied_again_when_the_replica_comes_back_with_the_section), "r2");
        await using var db = rig.Db;
        var execution = new FakeExecution(Feature, x);

        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)])), ("r2", Report("r2", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(2);
        head!.ActiveVersion.Should().Be(2);
        head.ReleasedBy.Should().BeNull("the activation ends the release");
        execution.JudgeCalls.Should().Be(1);
    }

    [Fact]
    public async Task A_released_feature_is_not_reactivated_in_the_window_between_the_release_and_the_replicas_first_report()
    {
        var (rig, x, owner) = await ReleasedByAsync(nameof(A_released_feature_is_not_reactivated_in_the_window_between_the_release_and_the_replicas_first_report), "r2");
        await using var db = rig.Db;
        var execution = new FakeExecution(Feature, x);

        await PassOver(RosterWithLeases(["r2"], ("r1", Report("r1", [Declares(x.Sha)])), ("r2", null)), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(1, "the releaser holds a member lease and has not reported yet");
        head!.ActiveVersion.Should().BeNull();
        execution.JudgeCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_replica_that_joins_and_releases_after_the_pass_started_still_blocks_the_activation()
    {
        var rig = await StartAsync(nameof(A_replica_that_joins_and_releases_after_the_pass_started_still_blocks_the_activation));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var execution = new FakeExecution(Feature, x);
        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);
        (await ReadAsync(rig.Database)).Head!.ActiveVersion.Should().NotBeNull();
        var before = await RosterWithLeases([], ("r1", Report("r1", [Declares(x.Sha)]))).ReadAsync(CancellationToken.None);
        var after = await RosterWithLeases(["r2"], ("r1", Report("r1", [Declares(x.Sha)]))).ReadAsync(CancellationToken.None);
        var reads = 0;
        var reader = Substitute.For<IReplicaRosterReader>();
        reader.ReadAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (Interlocked.Increment(ref reads) > 1) return after;
            await new AppliedSnapshotUnmanager(world.UnmanageTargets((_, _, _) => Task.CompletedTask), time).RunAsync(rig.Db, changeLog, "r2", CancellationToken.None);
            return before;
        });
        var judged = new FakeExecution(Feature, x);

        await PassOver(reader, judged).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(1, "the releaser joined before it released, and its lease is read after the head that shows the release");
        head!.ActiveVersion.Should().BeNull();
        judged.JudgeCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_released_feature_is_applied_at_once_when_the_lease_of_the_replica_that_released_it_has_expired()
    {
        var (rig, x, owner) = await ReleasedByAsync(nameof(A_released_feature_is_applied_at_once_when_the_lease_of_the_replica_that_released_it_has_expired), "r2");
        await using var db = rig.Db;
        var execution = new FakeExecution(Feature, x);

        await PassOver(RosterWithLeases([], ("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(2, "no process of the releaser exists any more, so the fleet's agreement on the re-managed declaration activates");
        head!.ActiveVersion.Should().Be(2);
        head.ReleasedBy.Should().BeNull();
    }

    [Fact]
    public async Task A_replica_that_released_the_head_and_died_mid_roll_lets_the_old_declaration_come_back_until_the_next_replica_without_the_section_releases_again()
    {
        var (rig, x, owner) = await ReleasedByAsync(nameof(A_replica_that_released_the_head_and_died_mid_roll_lets_the_old_declaration_come_back_until_the_next_replica_without_the_section_releases_again), "r2");
        await using var db = rig.Db;
        var execution = new FakeExecution(Feature, x);
        await PassOver(RosterWithLeases(["r2"], ("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);
        (await ReadAsync(rig.Database)).Versions.Should().Be(1, "r2 is alive, so the release holds");

        await PassOver(RosterWithLeases([], ("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);
        var reactivated = await ReadAsync(rig.Database);
        reactivated.Versions.Should().Be(2, "r2 died, so its release no longer holds and the old declaration is applied again");
        reactivated.Head!.ActiveVersion.Should().Be(2);

        await new AppliedSnapshotUnmanager(world.UnmanageTargets((_, _, _) => Task.CompletedTask), time).RunAsync(rig.Db, changeLog, "r3", CancellationToken.None);
        await PassOver(RosterWithLeases(["r3"], ("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(2, "the next replica without the section released again and its release holds while it lives");
        head!.ActiveVersion.Should().BeNull();
        head.ReleasedBy.Should().Be("r3");
    }

    [Fact]
    public async Task Failing_effects_are_recorded_as_failing_effects_and_cleared_when_they_succeed()
    {
        var rig = await StartAsync(nameof(Failing_effects_are_recorded_as_failing_effects_and_cleared_when_they_succeed));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var roster = Roster(("r1", Report("r1", [Declares(x.Sha)])));
        var owner = await rig.Tenures.TakeOverAsync("r1");

        await PassOver(roster, new FakeExecution(Feature, x) { EffectsFail = true }).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var failed = (await ReadAsync(rig.Database)).Head!;
        failed.EffectsError.Should().NotBeNullOrWhiteSpace();
        failed.EffectsFailingSince.Should().Be(time.GetUtcNow());
        failed.PendingSha.Should().BeNull("a declaration that is active is not pending");

        await PassOver(roster, new FakeExecution(Feature, x)).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var healed = (await ReadAsync(rig.Database)).Head!;
        healed.EffectsError.Should().BeNull();
        healed.EffectsFailingSince.Should().BeNull();
        healed.EffectsDoneVersion.Should().Be(1);
    }

    [Fact]
    public async Task An_owner_without_a_local_declaration_records_the_blocker_and_never_activates()
    {
        var rig = await StartAsync(nameof(An_owner_without_a_local_declaration_records_the_blocker_and_never_activates));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var undeclared = new FakeExecution(Feature, null);

        await PassOver(Roster(("r1", Report("r1", [])), ("r2", Report("r2", [Declares(x.Sha)])), ("r3", Report("r3", [Declares(x.Sha)]))), undeclared)
            .RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(0);
        head!.ActiveVersion.Should().BeNull();
        head.PendingSha.Should().Be(x.Sha);
        head.PendingCode.Should().Be(AppliedSnapshotPass.FleetNotAgreedCode);
        head.PendingReason.Should().Contain("r1").And.Contain("does not declare");
        undeclared.JudgeCalls.Should().Be(0);
    }

    [Fact]
    public async Task One_version_is_read_by_its_number_and_a_missing_one_reads_as_nothing()
    {
        var rig = await StartAsync(nameof(One_version_is_read_by_its_number_and_a_missing_one_reads_as_nothing));
        await using var db = rig.Db;
        var store = StoreOn(db);
        var a = await world.CandidateAsync(("Name", "a"));
        await store.ActivateAsync(a);
        await store.ActivateAsync(await world.CandidateAsync(("Name", "b")));

        var first = await store.ReadVersionAsync(Feature, 1);

        first!.Sha.Should().Be(a.Sha);
        JsonNode.DeepEquals(JsonNode.Parse(first.Document), JsonNode.Parse(a.Document)).Should().BeTrue("the stored document is the declared one, whatever the whitespace");
        (await store.ReadVersionAsync(Feature, 9)).Should().BeNull();
    }

    private async Task AssertNothingPendingAndQuietAsync(Rig rig, AppliedSnapshotStore store)
    {
        var head = (await ReadAsync(rig.Database)).Head!;
        head.PendingSha.Should().BeNull("nobody declares anything, so nothing waits");
        var alerts = Substitute.For<Reeve.Application.Alerts.IAlertRegistry>();
        var open = Substitute.For<Reeve.Application.Alerts.IOpenAlertReader>();
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);
        time.Advance(TimeSpan.FromMinutes(16));

        await new AppliedSnapshotPendingAlerts(alerts, open, time, NullLogger<AppliedSnapshotPendingAlerts>.Instance)
            .ReconcileAsync(await store.ReadHeadsAsync(), CancellationToken.None);

        await alerts.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default, default);
    }

    [Fact]
    public async Task A_finished_un_manage_leaves_nothing_pending_once_the_replica_is_back_in_the_roster_and_raises_no_alert()
    {
        var (rig, _, owner) = await ReleasedByAsync(nameof(A_finished_un_manage_leaves_nothing_pending_once_the_replica_is_back_in_the_roster_and_raises_no_alert), "r2");
        await using var db = rig.Db;

        await PassOver(Roster(("r1", Report("r1", [])), ("r2", Report("r2", []))), new FakeExecution(Feature, null)).RunAsync(owner, StoreOn(db), CancellationToken.None);

        await AssertNothingPendingAndQuietAsync(rig, StoreOn(db));
    }

    [Fact]
    public async Task A_finished_un_manage_leaves_nothing_pending_when_the_lease_of_the_releaser_is_gone_and_raises_no_alert()
    {
        var (rig, _, owner) = await ReleasedByAsync(nameof(A_finished_un_manage_leaves_nothing_pending_when_the_lease_of_the_releaser_is_gone_and_raises_no_alert), "r2");
        await using var db = rig.Db;

        await PassOver(RosterWithLeases([], ("r1", Report("r1", []))), new FakeExecution(Feature, null)).RunAsync(owner, StoreOn(db), CancellationToken.None);

        await AssertNothingPendingAndQuietAsync(rig, StoreOn(db));
    }

    [Fact]
    public async Task A_release_that_blocks_for_fifteen_minutes_raises_the_alert_once_and_keeps_it_when_the_replica_rejoins_without_the_section()
    {
        var (rig, x, owner) = await ReleasedByAsync(nameof(A_release_that_blocks_for_fifteen_minutes_raises_the_alert_once_and_keeps_it_when_the_replica_rejoins_without_the_section), "r2");
        await using var db = rig.Db;
        var execution = new FakeExecution(Feature, x);
        await PassOver(RosterWithLeases(["r2"], ("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);
        var began = (await ReadAsync(rig.Database)).Head!.PendingSince;
        time.Advance(TimeSpan.FromMinutes(20));

        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)])), ("r2", Report("r2", []))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var head = (await ReadAsync(rig.Database)).Head!;
        head.PendingSince.Should().Be(began, "the same declaration has been blocked the whole time, whoever blocks it");
        head.PendingReason.Should().Contain("does not declare");
        var alerts = Substitute.For<Reeve.Application.Alerts.IAlertRegistry>();
        var open = Substitute.For<Reeve.Application.Alerts.IOpenAlertReader>();
        open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);
        await new AppliedSnapshotPendingAlerts(alerts, open, time, NullLogger<AppliedSnapshotPendingAlerts>.Instance)
            .ReconcileAsync(await StoreOn(db).ReadHeadsAsync(), CancellationToken.None);
        await alerts.Received(1).RaiseAsync(Arg.Any<Reeve.Application.Alerts.AlertRaiseRequest>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    private async Task<AppliedSnapshotHead?> HeadOfAsync(string database, string feature)
    {
        await using var verify = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);
        return await StoreOn(verify).ReadHeadAsync(feature);
    }

    private static AppliedSnapshotCandidate OfFeature(string feature, char sha, AppliedSnapshotCandidate like) =>
        new(feature, new string(sha, 64), like.SchemaVersion, like.Document);

    private static DeclaredSnapshotStatus DeclaresFeature(AppliedSnapshotCandidate candidate) => new(candidate.Feature, candidate.Sha, null, []);

    [Fact]
    public async Task A_feature_that_cannot_be_processed_does_not_stop_the_features_after_it()
    {
        var rig = await StartAsync(nameof(A_feature_that_cannot_be_processed_does_not_stop_the_features_after_it));
        await using var db = rig.Db;
        var like = await world.CandidateAsync(("Name", "a"));
        var alpha = OfFeature("feature-alpha", 'a', like);
        var beta = OfFeature("feature-beta", 'b', like);
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var roster = Roster(("r1", Report("r1", [DeclaresFeature(alpha), DeclaresFeature(beta)])));
        var failing = new FakeExecution(alpha.Feature, alpha) { OnCandidateRead = () => throw new InvalidOperationException("The declaration cannot be read.") };

        await PassOver(roster, failing, new FakeExecution(beta.Feature, beta)).RunAsync(owner, StoreOn(db), CancellationToken.None);

        (await HeadOfAsync(rig.Database, beta.Feature))!.ActiveSha.Should().Be(beta.Sha);
    }

    [Fact]
    public async Task A_lost_tenure_ends_the_pass_instead_of_being_logged_and_retried()
    {
        var rig = await StartAsync(nameof(A_lost_tenure_ends_the_pass_instead_of_being_logged_and_retried));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var execution = new FakeExecution(Feature, x) { OnCandidateRead = () => throw new OwnershipLostException() };

        var pass = () => PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        await pass.Should().ThrowAsync<OwnershipLostException>();
    }

    [Fact]
    public async Task A_database_fault_ends_the_pass_instead_of_being_logged_and_retried()
    {
        var rig = await StartAsync(nameof(A_database_fault_ends_the_pass_instead_of_being_logged_and_retried));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var execution = new FakeExecution(Feature, x) { OnCandidateRead = () => throw new NpgsqlException("The database is down.") };

        var pass = () => PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        await pass.Should().ThrowAsync<NpgsqlException>();
    }

    [Fact]
    public async Task A_failure_that_arrives_with_a_cancellation_ends_the_pass()
    {
        var rig = await StartAsync(nameof(A_failure_that_arrives_with_a_cancellation_ends_the_pass));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        using var cancelled = new CancellationTokenSource();
        var execution = new FakeExecution(Feature, x)
        {
            OnCandidateRead = () =>
            {
                cancelled.Cancel();
                throw new InvalidOperationException("The declaration cannot be read.");
            },
        };

        var pass = () => PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), cancelled.Token);

        await pass.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_database_fault_in_the_effects_ends_the_pass_instead_of_being_recorded_as_a_failed_effect()
    {
        var rig = await StartAsync(nameof(A_database_fault_in_the_effects_ends_the_pass_instead_of_being_recorded_as_a_failed_effect));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var execution = new FakeExecution(Feature, x) { EffectsThrow = () => new NpgsqlException("The database is down.") };

        var pass = () => PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        await pass.Should().ThrowAsync<NpgsqlException>();
    }

    [Fact]
    public async Task Effects_that_fail_while_the_pass_is_being_cancelled_end_the_pass_instead_of_being_recorded_as_a_failed_effect()
    {
        var rig = await StartAsync(nameof(Effects_that_fail_while_the_pass_is_being_cancelled_end_the_pass_instead_of_being_recorded_as_a_failed_effect));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        using var cancelled = new CancellationTokenSource();
        var execution = new FakeExecution(Feature, x)
        {
            EffectsThrow = () =>
            {
                cancelled.Cancel();
                return new InvalidOperationException("The effect failed.");
            },
        };

        var pass = () => PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), cancelled.Token);

        await pass.Should().ThrowAsync<InvalidOperationException>();
    }

    private async Task<(Rig Rig, Tenure Owner, AppliedSnapshotCandidate X, AppliedSnapshotCandidate Y)> EffectsOwedAsync(string name)
    {
        var rig = await StartAsync(name);
        var x = await world.CandidateAsync(("Name", "x"));
        var y = await world.CandidateAsync(("Name", "y"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), new FakeExecution(Feature, x) { EffectsFail = true }).RunAsync(owner, StoreOn(rig.Db), CancellationToken.None);
        (await ReadAsync(rig.Database)).Head!.EffectsDoneVersion.Should().BeNull("the effects of the first version are owed");
        return (rig, owner, x, y);
    }

    [Fact]
    public async Task Effects_that_are_owed_and_fail_again_hold_back_the_next_declaration()
    {
        var (rig, owner, _, y) = await EffectsOwedAsync(nameof(Effects_that_are_owed_and_fail_again_hold_back_the_next_declaration));
        await using var db = rig.Db;
        var next = new FakeExecution(Feature, y) { EffectsFail = true };

        await PassOver(Roster(("r1", Report("r1", [Declares(y.Sha)]))), next).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(1, "nothing new is activated while the effects of the active version are owed");
        head!.EffectsError.Should().NotBeNullOrWhiteSpace();
        head.PendingSha.Should().Be(y.Sha, "the declaration that waits for the effects is the pending one");
        head.PendingCode.Should().Be(AppliedSnapshotPass.EffectsNotDoneCode);
        head.PendingReason.Should().NotContain(head.EffectsError!, "the effects error has its own state and alert reason");
        next.JudgeCalls.Should().Be(0);
    }

    [Fact]
    public async Task Effects_that_finish_late_let_the_same_pass_go_on_to_the_next_declaration()
    {
        var (rig, owner, _, y) = await EffectsOwedAsync(nameof(Effects_that_finish_late_let_the_same_pass_go_on_to_the_next_declaration));
        await using var db = rig.Db;
        var next = new FakeExecution(Feature, y);

        await PassOver(Roster(("r1", Report("r1", [Declares(y.Sha)]))), next).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(2);
        head!.ActiveSha.Should().Be(y.Sha);
        head.EffectsDoneVersion.Should().Be(2);
        next.EffectsRun.Should().Be(2, "the owed effects of the first version and then those of the second");
    }

    [Fact]
    public async Task An_owner_that_lost_its_tenure_runs_no_owed_effects()
    {
        var (rig, _, x, _) = await EffectsOwedAsync(nameof(An_owner_that_lost_its_tenure_runs_no_owed_effects));
        await using var db = rig.Db;
        var next = new FakeExecution(Feature, x);
        var revoked = new TestOwnedContext(AppliedSnapshotExecutor.Key);
        revoked.Revoke();

        var pass = () => PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), next).RunAsync(revoked, StoreOn(db), CancellationToken.None);

        await pass.Should().ThrowAsync<OwnershipLostException>();
        next.EffectsRun.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_effect_is_recorded_without_the_text_of_the_exception_that_caused_it()
    {
        var rig = await StartAsync(nameof(A_failed_effect_is_recorded_without_the_text_of_the_exception_that_caused_it));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var execution = new FakeExecution(Feature, x) { EffectsThrow = () => new InvalidOperationException("password=hunter2 in the connection string") };

        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var head = (await ReadAsync(rig.Database)).Head!;
        head.EffectsError.Should().NotBeNullOrWhiteSpace().And.NotContain("hunter2");
        head.PendingSha.Should().BeNull();
    }

    [Fact]
    public async Task A_failed_effect_the_kernel_can_explain_is_recorded_with_its_explanation()
    {
        var rig = await StartAsync(nameof(A_failed_effect_the_kernel_can_explain_is_recorded_with_its_explanation));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var execution = new FakeExecution(Feature, x) { EffectsThrow = () => new AppliedSnapshotEffectsException("Token (vault:kv/app#token) cannot be resolved on this replica.") };

        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        (await ReadAsync(rig.Database)).Head!.EffectsError.Should().Contain("vault:kv/app#token");
    }

    [Fact]
    public async Task A_replica_that_lost_its_declaration_records_what_the_rest_of_the_fleet_declares_as_the_one_that_waits()
    {
        var rig = await StartAsync(nameof(A_replica_that_lost_its_declaration_records_what_the_rest_of_the_fleet_declares_as_the_one_that_waits));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var y = await world.CandidateAsync(("Name", "y"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)])), ("r2", Report("r2", [Declares(x.Sha)]))), new FakeExecution(Feature, x))
            .RunAsync(owner, StoreOn(db), CancellationToken.None);

        await PassOver(Roster(("r1", Report("r1", [])), ("r2", Report("r2", [Declares(y.Sha)]))), new FakeExecution(Feature, null))
            .RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(1);
        head!.ActiveSha.Should().Be(x.Sha);
        head.PendingSha.Should().Be(y.Sha);
        head.PendingReason.Should().Contain("r1").And.Contain("does not declare");
        head.PendingCode.Should().Be(AppliedSnapshotPass.FleetNotAgreedCode);
    }

    [Fact]
    public async Task A_split_fleet_records_the_declaration_that_sorts_first_when_the_replicas_are_tied_whether_or_not_the_owner_declares_it()
    {
        var y = await world.CandidateAsync(("Name", "y"));
        var z = await world.CandidateAsync(("Name", "z"));
        var smallest = new[] { y.Sha, z.Sha }.Min(StringComparer.Ordinal);

        foreach (var (name, owned) in new (string, AppliedSnapshotCandidate?)[] { ("none", null), ("y", y), ("z", z) })
        {
            var rig = await StartAsync($"{nameof(A_split_fleet_records_the_declaration_that_sorts_first_when_the_replicas_are_tied_whether_or_not_the_owner_declares_it)}_{name}");
            await using var db = rig.Db;
            var owner = await rig.Tenures.TakeOverAsync("r1");

            await PassOver(Roster(("r1", Report("r1", [Declares(y.Sha)])), ("r2", Report("r2", [Declares(z.Sha)]))), new FakeExecution(Feature, owned))
                .RunAsync(owner, StoreOn(db), CancellationToken.None);

            (await ReadAsync(rig.Database)).Head!.PendingSha.Should().Be(smallest, $"owner declaring {name}");
        }
    }

    [Fact]
    public async Task A_split_fleet_records_the_declaration_most_replicas_declare_as_the_one_that_waits_even_when_the_owner_declares_another()
    {
        var rig = await StartAsync(nameof(A_split_fleet_records_the_declaration_most_replicas_declare_as_the_one_that_waits_even_when_the_owner_declares_another));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var y = await world.CandidateAsync(("Name", "y"));
        var owner = await rig.Tenures.TakeOverAsync("r1");

        await PassOver(Roster(("r1", Report("r1", [Declares(y.Sha)])), ("r2", Report("r2", [Declares(x.Sha)])), ("r3", Report("r3", [Declares(x.Sha)]))), new FakeExecution(Feature, y))
            .RunAsync(owner, StoreOn(db), CancellationToken.None);

        (await ReadAsync(rig.Database)).Head!.PendingSha.Should().Be(x.Sha);
    }

    [Fact]
    public async Task A_pending_record_clears_when_the_fleet_agrees_again_on_the_declaration_that_is_already_active()
    {
        var rig = await StartAsync(nameof(A_pending_record_clears_when_the_fleet_agrees_again_on_the_declaration_that_is_already_active));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var y = await world.CandidateAsync(("Name", "y"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var execution = new FakeExecution(Feature, x);
        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);
        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)])), ("r2", Report("r2", [Declares(y.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);
        (await ReadAsync(rig.Database)).Head!.PendingSha.Should().Be(y.Sha);

        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)])), ("r2", Report("r2", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var head = (await ReadAsync(rig.Database)).Head!;
        head.PendingSha.Should().BeNull();
        head.PendingCode.Should().BeNull();
        head.ActiveSha.Should().Be(x.Sha);
    }

    [Fact]
    public async Task A_replica_that_declares_nothing_while_the_fleet_declares_something_records_that_it_does_not_declare_the_feature()
    {
        var rig = await StartAsync(nameof(A_replica_that_declares_nothing_while_the_fleet_declares_something_records_that_it_does_not_declare_the_feature));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var owner = await rig.Tenures.TakeOverAsync("r1");

        await PassOver(Roster(("r1", Report("r1", [])), ("r2", Report("r2", [Declares(x.Sha)]))), new FakeExecution(Feature, null))
            .RunAsync(owner, StoreOn(db), CancellationToken.None);

        var head = (await ReadAsync(rig.Database)).Head!;
        head.PendingSha.Should().Be(x.Sha);
        head.PendingCode.Should().Be(AppliedSnapshotPass.FleetNotAgreedCode);
        head.PendingReason.Should().Contain("r1").And.Contain("does not declare").And.NotContain("different");
    }

    [Fact]
    public async Task An_owner_that_has_no_declaration_while_its_own_report_still_names_one_writes_nothing_until_the_report_catches_up()
    {
        var rig = await StartAsync(nameof(An_owner_that_has_no_declaration_while_its_own_report_still_names_one_writes_nothing_until_the_report_catches_up));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var owner = await rig.Tenures.TakeOverAsync("r1");

        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), new FakeExecution(Feature, null)).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(0);
        head?.PendingSha.Should().BeNull("the fleet agrees on what the reports say; the owner's candidate lags its own report for a moment and decides nothing");
    }

    [Fact]
    public async Task A_release_that_lands_while_the_owner_judges_is_not_overwritten_by_the_activation()
    {
        var rig = await StartAsync(nameof(A_release_that_lands_while_the_owner_judges_is_not_overwritten_by_the_activation));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var y = await world.CandidateAsync(("Name", "y"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), new FakeExecution(Feature, x)).RunAsync(owner, StoreOn(db), CancellationToken.None);
        var judging = new FakeExecution(Feature, y)
        {
            OnJudge = async () =>
            {
                await using var other = await TestDbContextFactory.CreateAsync(rig.Database, ensureFresh: false);
                await other.Database.ExecuteSqlAsync(
                    $"UPDATE core.applied_snapshot_heads SET active_version = NULL, released_by = 'r2', released_at_utc = {time.GetUtcNow()} WHERE feature = {Feature}");
            }
        };

        await PassOver(Roster(("r1", Report("r1", [Declares(y.Sha)]))), judging).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(1, "the head changed after the fleet was evaluated, so nothing is activated on that evaluation");
        head!.ActiveVersion.Should().BeNull();
        head.ReleasedBy.Should().Be("r2", "the release fact is still there for the next evaluation");
        judging.JudgeCalls.Should().Be(1);
    }

    [Fact]
    public async Task An_activation_by_another_writer_while_the_owner_judges_is_not_stacked_under_a_second_version()
    {
        var rig = await StartAsync(nameof(An_activation_by_another_writer_while_the_owner_judges_is_not_stacked_under_a_second_version));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var y = await world.CandidateAsync(("Name", "y"));
        var z = await world.CandidateAsync(("Name", "z"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), new FakeExecution(Feature, x)).RunAsync(owner, StoreOn(db), CancellationToken.None);
        var judging = new FakeExecution(Feature, y)
        {
            OnJudge = async () =>
            {
                await using var other = await TestDbContextFactory.CreateAsync(rig.Database, ensureFresh: false);
                await StoreOn(other).ActivateAsync(z);
            }
        };

        await PassOver(Roster(("r1", Report("r1", [Declares(y.Sha)]))), judging).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(2);
        head!.ActiveSha.Should().Be(z.Sha, "the evaluation was taken against another active version");
    }

    [Fact]
    public async Task An_owner_whose_declaration_is_not_the_one_the_fleet_agreed_on_activates_nothing_and_judges_nothing()
    {
        var rig = await StartAsync(nameof(An_owner_whose_declaration_is_not_the_one_the_fleet_agreed_on_activates_nothing_and_judges_nothing));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var y = await world.CandidateAsync(("Name", "y"));
        var owner = await rig.Tenures.TakeOverAsync("r1");
        var execution = new FakeExecution(Feature, y);

        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), execution).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(0);
        head?.ActiveVersion.Should().BeNull();
        execution.JudgeCalls.Should().Be(0);
    }

    [Fact]
    public async Task Failing_effects_do_not_hold_back_the_record_of_a_fleet_that_does_not_agree()
    {
        var (rig, owner, x, y) = await EffectsOwedAsync(nameof(Failing_effects_do_not_hold_back_the_record_of_a_fleet_that_does_not_agree));
        await using var db = rig.Db;

        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)])), ("r2", Report("r2", [Declares(y.Sha)]))), new FakeExecution(Feature, x) { EffectsFail = true })
            .RunAsync(owner, StoreOn(db), CancellationToken.None);

        var head = (await ReadAsync(rig.Database)).Head!;
        head.EffectsError.Should().NotBeNullOrWhiteSpace();
        head.PendingSha.Should().Be(y.Sha);
        head.PendingCode.Should().Be(AppliedSnapshotPass.FleetNotAgreedCode);
    }

    [Fact]
    public async Task A_fleet_that_agrees_on_the_active_declaration_leaves_failing_effects_recorded()
    {
        var (rig, owner, x, _) = await EffectsOwedAsync(nameof(A_fleet_that_agrees_on_the_active_declaration_leaves_failing_effects_recorded));
        await using var db = rig.Db;

        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)]))), new FakeExecution(Feature, x) { EffectsFail = true })
            .RunAsync(owner, StoreOn(db), CancellationToken.None);

        var head = (await ReadAsync(rig.Database)).Head!;
        head.PendingSha.Should().BeNull();
        head.EffectsError.Should().NotBeNullOrWhiteSpace("agreement on the active declaration clears a refusal, never failing effects");
    }

    [Fact]
    public async Task Succeeding_effects_clear_the_failing_effects_and_leave_a_refusal_of_another_declaration_in_place()
    {
        var (rig, owner, x, y) = await EffectsOwedAsync(nameof(Succeeding_effects_clear_the_failing_effects_and_leave_a_refusal_of_another_declaration_in_place));
        await using var db = rig.Db;
        var roster = Roster(("r1", Report("r1", [Declares(x.Sha)])), ("r2", Report("r2", [Declares(y.Sha)])));

        await PassOver(roster, new FakeExecution(Feature, x)).RunAsync(owner, StoreOn(db), CancellationToken.None);

        var head = (await ReadAsync(rig.Database)).Head!;
        head.EffectsError.Should().BeNull();
        head.EffectsDoneVersion.Should().Be(1);
        head.PendingSha.Should().Be(y.Sha);
    }

    [Fact]
    public async Task A_feature_that_the_build_of_the_owner_does_not_know_is_still_evaluated_and_recorded_as_waiting()
    {
        var rig = await StartAsync(nameof(A_feature_that_the_build_of_the_owner_does_not_know_is_still_evaluated_and_recorded_as_waiting));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var owner = await rig.Tenures.TakeOverAsync("r1");

        await PassOver(Roster(("r1", Report("r1", [Declares(x.Sha)])), ("r2", Report("r2", [Declares(x.Sha)]))))
            .RunAsync(owner, StoreOn(db), CancellationToken.None);

        var (head, versions) = await ReadAsync(rig.Database);
        versions.Should().Be(0);
        head!.PendingSha.Should().Be(x.Sha);
        head.PendingCode.Should().Be(AppliedSnapshotPass.ExecutorLacksFeatureCode);
    }

    [Fact]
    public async Task A_declaration_that_is_not_active_is_recorded_as_waiting_by_an_owner_that_registers_no_feature_at_all()
    {
        var rig = await StartAsync(nameof(A_declaration_that_is_not_active_is_recorded_as_waiting_by_an_owner_that_registers_no_feature_at_all));
        await using var db = rig.Db;
        var x = await world.CandidateAsync(("Name", "x"));
        var y = await world.CandidateAsync(("Name", "y"));
        var store = StoreOn(db);
        await store.ActivateAsync(x);
        var owner = await rig.Tenures.TakeOverAsync("r1");

        await PassOver(Roster(("r1", Report("r1", [Declares(y.Sha)]))))
            .RunAsync(owner, StoreOn(db), CancellationToken.None);

        var head = (await ReadAsync(rig.Database)).Head!;
        head.ActiveSha.Should().Be(x.Sha);
        head.PendingSha.Should().Be(y.Sha);
    }

    private sealed class FakeExecution(string feature, AppliedSnapshotCandidate? candidate) : IAppliedSnapshotExecution
    {
        private readonly AppliedSnapshotCandidate? declared = candidate;
        private int judgeCalls;
        private int effectsRun;

        public string Feature { get; } = feature;

        public AppliedSnapshotCandidate? Candidate
        {
            get
            {
                OnCandidateRead?.Invoke();
                return declared;
            }
        }

        public Action? OnCandidateRead { get; init; }

        public Func<Exception>? EffectsThrow { get; init; }

        public AppliedSnapshotVerdict Verdict { get; init; } = AppliedSnapshotVerdict.Applicable;

        public bool EffectsFail { get; init; }

        public int JudgeCalls => Volatile.Read(ref judgeCalls);

        public int EffectsRun => Volatile.Read(ref effectsRun);

        public Func<Task>? OnJudge { get; init; }

        public async Task<AppliedSnapshotVerdict> JudgeAsync(AppliedSnapshotCandidate candidate, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref judgeCalls);
            if (OnJudge is { } hook) await hook();
            return Verdict;
        }

        public Task RunEffectsAsync(AppliedSnapshotVersionRecord activated, CancellationToken cancellationToken)
        {
            if (EffectsThrow is { } fault) throw fault();
            if (EffectsFail) throw new InvalidOperationException("The owner died.");
            Interlocked.Increment(ref effectsRun);
            return Task.CompletedTask;
        }
    }

    private sealed class DatabaseSnapshotFence(OwnedContext owner, Func<Task>? afterCommit = null)
    {
        public async Task<IAppliedSnapshotTransaction> BeginAsync(ReeveDbContext db, CancellationToken cancellationToken)
        {
            owner.EnsureOwner();
            var tenure = (Tenure)owner;
            var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                await db.Database.ExecuteSqlRawAsync(
                    "SELECT reeve_cluster.assert_owner({0}, {1}, {2}, {3})", [tenure.Kind, tenure.Key, tenure.Token, tenure.Timeline], cancellationToken);
            }
            catch (PostgresException exception) when (exception.SqlState == "RC001")
            {
                await transaction.DisposeAsync();
                throw new OwnershipLostException("The database refused the tenure.", exception);
            }

            return new Fenced(transaction, afterCommit);
        }

        private sealed class Fenced(IDbContextTransaction inner, Func<Task>? afterCommit) : IAppliedSnapshotTransaction
        {
            public DbTransaction Transaction { get; } = inner.GetDbTransaction();

            public async Task CommitAsync(CancellationToken cancellationToken)
            {
                await inner.CommitAsync(cancellationToken);
                if (afterCommit is { } hook) await hook();
            }

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}
