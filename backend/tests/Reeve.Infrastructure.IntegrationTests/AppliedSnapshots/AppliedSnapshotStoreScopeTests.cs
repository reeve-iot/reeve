using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.AppliedSnapshots;

[Collection("InfrastructureIntegration")]
public sealed class AppliedSnapshotStoreScopeTests : IDisposable
{
    private const string Feature = AppliedSnapshotTestFeature.Key;

    private readonly AppliedSnapshotWorld world = new();
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 11, 12, 8, 0, 0, TimeSpan.Zero));
    private readonly TransactionProbeChangeLog changeLog = new();

    public void Dispose() => world.Dispose();

    private AppliedSnapshotStore StoreOn(ReeveDbContext db) => new(db, changeLog, time);

    private async Task<AppliedSnapshotCandidate> CandidateAsync(string name, string feature = Feature, char sha = 'a')
    {
        var like = await world.CandidateAsync(("Name", name));
        return new AppliedSnapshotCandidate(feature, $"{new string(sha, 63)}{name[0]}", like.SchemaVersion, like.Document);
    }

    [Theory]
    [InlineData("activate")]
    [InlineData("record")]
    [InlineData("mark")]
    [InlineData("clear")]
    [InlineData("effects")]
    public async Task Every_write_goes_through_the_transaction_it_is_given_and_changes_nothing_when_that_is_refused(string write)
    {
        var database = $"{nameof(Every_write_goes_through_the_transaction_it_is_given_and_changes_nothing_when_that_is_refused)}_{write}";
        await using var db = await TestDbContextFactory.CreateAsync(database);
        var store = StoreOn(db);
        var seeded = await CandidateAsync("a");
        await store.ActivateAsync(seeded);
        var candidate = await CandidateAsync("b", sha: 'b');
        if (write == "clear") await store.RecordRefusalAsync(Feature, candidate.Sha, "provider_in_use", "in use");
        var before = await store.ReadHeadAsync(Feature);
        AppliedSnapshotTransactionFactory refused = (_, _) => throw new OwnershipLostException();

        Func<Task> run = write switch
        {
            "activate" => () => store.ActivateAsync(candidate, refused),
            "record" => () => store.RecordRefusalAsync(Feature, candidate.Sha, "provider_in_use", "in use", refused),
            "mark" => () => store.MarkEffectsDoneAsync(Feature, before!.ActiveVersion!.Value, refused),
            "effects" => () => store.RecordEffectsFailureAsync(Feature, before!.ActiveVersion!.Value, "The effects failed.", refused),
            _ => () => store.ClearRefusalAsync(Feature, refused),
        };

        await run.Should().ThrowAsync<OwnershipLostException>();
        await using var verify = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);
        (await StoreOn(verify).ReadHeadAsync(Feature)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task A_hint_is_committed_with_its_change_entry()
    {
        const string database = nameof(A_hint_is_committed_with_its_change_entry);
        await using var db = await TestDbContextFactory.CreateAsync(database);

        await StoreOn(db).HintAsync(Feature);

        changeLog.Transactions.Should().ContainSingle();
        await using var verify = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);
        var status = await verify.Database.SqlQuery<string>($"SELECT pg_xact_status({changeLog.Transactions[0].ToString()}::text::xid8) AS \"Value\"").SingleAsync();
        status.Should().Be("committed");
    }

    [Fact]
    public async Task Marking_the_effects_of_one_feature_done_touches_neither_another_feature_nor_a_version_that_is_not_active()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(Marking_the_effects_of_one_feature_done_touches_neither_another_feature_nor_a_version_that_is_not_active));
        var store = StoreOn(db);
        await store.ActivateAsync(await CandidateAsync("a", "feature-alpha", 'a'));
        await store.ActivateAsync(await CandidateAsync("b", "feature-beta", 'b'));

        await store.MarkEffectsDoneAsync("feature-alpha", 2);
        (await store.ReadHeadAsync("feature-alpha"))!.EffectsDoneVersion.Should().BeNull("version 2 of the feature was never active");

        await store.MarkEffectsDoneAsync("feature-alpha", 1);
        (await store.ReadHeadAsync("feature-alpha"))!.EffectsDoneVersion.Should().Be(1);
        (await store.ReadHeadAsync("feature-beta"))!.EffectsDoneVersion.Should().BeNull("the other feature's effects did not run");
    }

    [Fact]
    public async Task All_the_heads_are_read_in_the_order_of_their_feature_names_each_with_its_active_sha()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(All_the_heads_are_read_in_the_order_of_their_feature_names_each_with_its_active_sha));
        var store = StoreOn(db);
        var beta = await CandidateAsync("b", "feature-beta", 'b');
        var alpha = await CandidateAsync("a", "feature-alpha", 'a');
        await store.ActivateAsync(beta);
        await store.ActivateAsync(alpha);

        var heads = await store.ReadHeadsAsync();

        heads.Select(head => head.Feature).Should().Equal("feature-alpha", "feature-beta");
        heads.Select(head => head.ActiveSha).Should().Equal(alpha.Sha, beta.Sha);
    }

    [Fact]
    public async Task Superseding_the_active_version_stamps_that_version_only_and_leaves_earlier_ones_and_other_features_alone()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(Superseding_the_active_version_stamps_that_version_only_and_leaves_earlier_ones_and_other_features_alone));
        var store = StoreOn(db);
        await store.ActivateAsync(await CandidateAsync("a", "feature-beta", 'b'));
        time.Advance(TimeSpan.FromMinutes(1));
        var betaSecondAt = time.GetUtcNow();
        await store.ActivateAsync(await CandidateAsync("b", "feature-beta", 'c'));
        await store.ActivateAsync(await CandidateAsync("a", "feature-alpha", 'a'));
        time.Advance(TimeSpan.FromHours(1));
        var alphaSecondAt = time.GetUtcNow();
        await store.ActivateAsync(await CandidateAsync("b", "feature-alpha", 'b'));
        time.Advance(TimeSpan.FromHours(1));
        var alphaThirdAt = time.GetUtcNow();

        await store.ActivateAsync(await CandidateAsync("c", "feature-alpha", 'c'));

        (await store.ListVersionsAsync("feature-alpha")).Select(version => version.SupersededAt)
            .Should().Equal(new DateTimeOffset?[] { alphaSecondAt, alphaThirdAt, null });
        (await store.ListVersionsAsync("feature-beta")).Select(version => version.SupersededAt)
            .Should().Equal(new DateTimeOffset?[] { betaSecondAt, null });
    }

    private sealed class TransactionProbeChangeLog : IChangeLog
    {
        public List<long> Transactions { get; } = [];

        public async Task<long> AppendAsync(DbTransaction transaction, IReadOnlyCollection<ChangeEntry> entries, CancellationToken cancellationToken)
        {
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT txid_current()";
            Transactions.Add((long)(await command.ExecuteScalarAsync(cancellationToken))!);
            return Transactions.Count;
        }
    }
}
