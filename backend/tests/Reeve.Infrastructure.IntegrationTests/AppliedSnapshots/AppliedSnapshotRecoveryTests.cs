using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.AppliedSnapshots;

[Collection("InfrastructureIntegration")]
public sealed class AppliedSnapshotRecoveryTests : IDisposable
{
    private const string Feature = AppliedSnapshotTestFeature.Key;
    private const string Late = "vault:kv/app#late";

    private readonly AppliedSnapshotWorld world = new();
    private readonly IChangeLog changeLog = Substitute.For<IChangeLog>();
    private readonly FakeTimeProvider time = new();

    public void Dispose() => world.Dispose();

    private AppliedSnapshotRecovery RecoveryOn(string database, AppliedSnapshotState? state) => new(
        async _ => new RecoveryScope(await TestDbContextFactory.CreateAsync(database, ensureFresh: false), changeLog),
        world.Loaders(), () => state, time, NullLogger<AppliedSnapshotRecovery>.Instance);

    [Fact]
    public async Task A_snapshot_left_unserved_by_an_unresolved_reference_raises_a_hint_once_the_reference_resolves()
    {
        const string database = nameof(A_snapshot_left_unserved_by_an_unresolved_reference_raises_a_hint_once_the_reference_resolves);
        await using var db = await TestDbContextFactory.CreateAsync(database);
        await new AppliedSnapshotStore(db, Substitute.For<IChangeLog>(), TimeProvider.System)
            .ActivateAsync(await world.CandidateAsync(("Name", "a"), ("Token_REF", Late)));
        var unserved = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>
        {
            [Feature] = new(Feature, 1, new string('a', 64), null, [new("Token", Late)], null),
        });
        var recovery = RecoveryOn(database, unserved);

        await recovery.PassAsync(CancellationToken.None);
        await changeLog.DidNotReceiveWithAnyArgs().AppendAsync(default!, default!, default);
        world.Resolver.Values[Late] = "late-secret-value";
        await recovery.PassAsync(CancellationToken.None);

        await changeLog.Received(1).AppendAsync(
            Arg.Any<System.Data.Common.DbTransaction>(),
            Arg.Is<IReadOnlyCollection<ChangeEntry>>(entries => entries.Single() == new ChangeEntry(AppliedSnapshotReconciler.Type, Feature)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_served_snapshot_raises_no_hint()
    {
        const string database = nameof(A_served_snapshot_raises_no_hint);
        await using var db = await TestDbContextFactory.CreateAsync(database);
        await new AppliedSnapshotStore(db, Substitute.For<IChangeLog>(), TimeProvider.System)
            .ActivateAsync(await world.CandidateAsync(("Name", "a")));
        var served = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>
        {
            [Feature] = new(Feature, 1, new string('a', 64), new AppliedSnapshotTestConfig { Name = "a" }, [], null),
        });

        await RecoveryOn(database, served).PassAsync(CancellationToken.None);

        await changeLog.DidNotReceiveWithAnyArgs().AppendAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_replica_without_a_generation_yet_does_nothing()
    {
        const string database = nameof(A_replica_without_a_generation_yet_does_nothing);
        await using var db = await TestDbContextFactory.CreateAsync(database);

        await RecoveryOn(database, null).PassAsync(CancellationToken.None);

        await changeLog.DidNotReceiveWithAnyArgs().AppendAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_reference_that_flaps_hints_at_most_once_per_backoff()
    {
        const string database = nameof(A_reference_that_flaps_hints_at_most_once_per_backoff);
        await using var db = await TestDbContextFactory.CreateAsync(database);
        await new AppliedSnapshotStore(db, Substitute.For<IChangeLog>(), TimeProvider.System)
            .ActivateAsync(await world.CandidateAsync(("Name", "a"), ("Token_REF", Late)));
        world.Resolver.Values[Late] = "late-secret-value";
        var unserved = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>
        {
            [Feature] = new(Feature, 1, new string('a', 64), null, [new("Token", Late)], null),
        });
        var recovery = RecoveryOn(database, unserved);

        await recovery.PassAsync(CancellationToken.None);
        time.Advance(AppliedSnapshotRecovery.Interval);
        await recovery.PassAsync(CancellationToken.None);
        await changeLog.Received(1).AppendAsync(Arg.Any<System.Data.Common.DbTransaction>(), Arg.Any<IReadOnlyCollection<ChangeEntry>>(), Arg.Any<CancellationToken>());
        time.Advance(AppliedSnapshotRecovery.HintBackoff);
        await recovery.PassAsync(CancellationToken.None);

        await changeLog.Received(2).AppendAsync(Arg.Any<System.Data.Common.DbTransaction>(), Arg.Any<IReadOnlyCollection<ChangeEntry>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_reference_that_does_not_answer_ends_the_recovery_pass_at_the_budget_of_the_load_and_hints_nothing()
    {
        const string database = nameof(A_reference_that_does_not_answer_ends_the_recovery_pass_at_the_budget_of_the_load_and_hints_nothing);
        await using var db = await TestDbContextFactory.CreateAsync(database);
        await new AppliedSnapshotStore(db, Substitute.For<IChangeLog>(), TimeProvider.System)
            .ActivateAsync(await world.CandidateAsync(("Name", "a"), ("Token_REF", Late)));
        world.Resolver.Hanging.Add(Late);
        var unserved = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>
        {
            [Feature] = new(Feature, 1, new string('a', 64), null, [new("Token", Late)], null),
        });

        var pass = RecoveryOn(database, unserved).PassAsync(CancellationToken.None);
        await world.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(30));
        world.Time.Advance(TimeSpan.FromSeconds(7));
        await pass;

        await changeLog.DidNotReceiveWithAnyArgs().AppendAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_snapshot_that_is_unserved_for_another_reason_than_a_reference_is_not_retried()
    {
        const string database = nameof(A_snapshot_that_is_unserved_for_another_reason_than_a_reference_is_not_retried);
        await using var db = await TestDbContextFactory.CreateAsync(database);
        await new AppliedSnapshotStore(db, Substitute.For<IChangeLog>(), TimeProvider.System)
            .ActivateAsync(await world.CandidateAsync(("Name", "a")));
        var unserved = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>
        {
            [Feature] = new(Feature, 1, new string('a', 64), null, [], "The snapshot was written under schema 9; this build reads up to 1"),
        });

        await RecoveryOn(database, unserved).PassAsync(CancellationToken.None);

        await changeLog.DidNotReceiveWithAnyArgs().AppendAsync(default!, default!, default);
    }

    private sealed class RecoveryScope(ReeveDbContext db, IChangeLog changeLog) : IAppliedSnapshotRecoveryScope
    {
        public ReeveDbContext Db { get; } = db;

        public IChangeLog ChangeLog { get; } = changeLog;

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
