using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.AppliedSnapshots;

[Collection("InfrastructureIntegration")]
public sealed class AppliedSnapshotUnmanageTests : IDisposable
{
    private const string Feature = AppliedSnapshotTestFeature.Key;

    private readonly AppliedSnapshotWorld world = new();
    private readonly IChangeLog changeLog = Substitute.For<IChangeLog>();
    private readonly List<AppliedSnapshotTestConfig> seeded = [];

    public void Dispose() => world.Dispose();

    private AppliedSnapshotStore StoreOn(ReeveDbContext db) => new(db, changeLog, TimeProvider.System);

    private AppliedSnapshotUnmanager Unmanager(Func<AppliedSnapshotTestConfig, ReeveDbContext, Task>? seed = null) => new(
        world.UnmanageTargets((config, db, _) =>
        {
            seeded.Add(config);
            return seed?.Invoke(config, db) ?? Task.CompletedTask;
        }), TimeProvider.System);

    [Fact]
    public async Task The_first_replica_without_the_section_seeds_the_rows_from_the_active_snapshot_and_releases_the_head()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(The_first_replica_without_the_section_seeds_the_rows_from_the_active_snapshot_and_releases_the_head));
        world.Resolver.Values["vault:kv/app#password"] = "vault-secret-value";
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a"), ("Limit", "7"), ("Token", "inline-secret-value"),
            ("Endpoints:0:Url", "https://a.example"), ("Endpoints:0:Password_REF", "vault:kv/app#password")));

        changeLog.ClearReceivedCalls();

        var released = await Unmanager().RunAsync(db, changeLog, "r1", CancellationToken.None);

        released.Should().Be(1);
        var config = seeded.Should().ContainSingle().Subject;
        config.Name.Should().Be("a");
        config.Limit.Should().Be(7);
        config.Token.Should().Be("inline-secret-value", "an inline secret is carried into the rows");
        config.Endpoints!.Single().Password.Should().Be("vault-secret-value", "a reference that still resolves is written");
        var head = (await StoreOn(db).ReadHeadAsync(Feature))!;
        head.ActiveVersion.Should().BeNull();
        head.PendingSha.Should().BeNull();
        head.PendingCode.Should().BeNull("a release is a fact of the head, not a refused declaration");
        head.ReleasedBy.Should().Be("r1", "the head records which replica stopped declaring the feature");
        head.ReleasedAt.Should().NotBeNull();
        await changeLog.Received(1).AppendAsync(
            Arg.Any<System.Data.Common.DbTransaction>(),
            Arg.Is<IReadOnlyCollection<ChangeEntry>>(entries => entries.Single() == new ChangeEntry(AppliedSnapshotReconciler.Type, Feature)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_reference_that_no_longer_resolves_is_left_not_set_and_the_rest_is_still_seeded()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_reference_that_no_longer_resolves_is_left_not_set_and_the_rest_is_still_seeded));
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a"), ("Token", "inline-secret-value"),
            ("Endpoints:0:Url", "https://a.example"), ("Endpoints:0:Password_REF", "vault:kv/app#gone")));

        await Unmanager().RunAsync(db, changeLog, "r1", CancellationToken.None);

        var config = seeded.Should().ContainSingle().Subject;
        config.Endpoints!.Single().Url.Should().Be("https://a.example");
        config.Endpoints!.Single().Password.Should().BeNull("an unresolved reference is not set");
        config.Token.Should().Be("inline-secret-value");
        (await StoreOn(db).ReadHeadAsync(Feature))!.ActiveVersion.Should().BeNull();
    }

    [Fact]
    public async Task A_reference_whose_secret_source_does_not_answer_refuses_the_release_and_leaves_the_head_active()
    {
        const string database = nameof(A_reference_whose_secret_source_does_not_answer_refuses_the_release_and_leaves_the_head_active);
        await using var db = await TestDbContextFactory.CreateAsync(database);
        world.Resolver.Unavailable.Add("vault:kv/app#password");
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a"),
            ("Endpoints:0:Url", "https://a.example"), ("Endpoints:0:Password_REF", "vault:kv/app#password")));
        changeLog.ClearReceivedCalls();

        var run = () => Unmanager().RunAsync(db, changeLog, "r1", CancellationToken.None);

        var refused = (await run.Should().ThrowAsync<AggregateException>()).Which.InnerExceptions.Should().ContainSingle().Which
            .Should().BeOfType<AppliedSnapshotReleaseException>().Subject;
        refused.Feature.Should().Be(Feature);
        refused.Reason.Should().Contain("Endpoints:0:Password").And.Contain("did not answer");
        seeded.Should().BeEmpty("a secret that is only unreachable is never written as not set");
        await using var verify = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);
        (await StoreOn(verify).ReadHeadAsync(Feature))!.ActiveVersion.Should().Be(1);
        await changeLog.DidNotReceiveWithAnyArgs().AppendAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_second_replica_that_boots_afterwards_finds_nothing_to_seed()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_second_replica_that_boots_afterwards_finds_nothing_to_seed));
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a")));
        await Unmanager().RunAsync(db, changeLog, "r1", CancellationToken.None);

        var again = await Unmanager().RunAsync(db, changeLog, "r1", CancellationToken.None);

        again.Should().Be(0);
        seeded.Should().ContainSingle();
    }

    [Fact]
    public async Task A_seed_that_fails_leaves_the_head_active_and_changes_nothing()
    {
        const string database = nameof(A_seed_that_fails_leaves_the_head_active_and_changes_nothing);
        await using var db = await TestDbContextFactory.CreateAsync(database);
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a")));
        changeLog.ClearReceivedCalls();

        var run = () => Unmanager((_, _) => throw new InvalidOperationException("The rows cannot be written.")).RunAsync(db, changeLog, "r1", CancellationToken.None);

        await run.Should().ThrowAsync<InvalidOperationException>();
        await using var verify = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);
        (await StoreOn(verify).ReadHeadAsync(Feature))!.ActiveVersion.Should().Be(1, "release and seed are one transaction");
        await changeLog.DidNotReceiveWithAnyArgs().AppendAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_feature_that_was_never_activated_is_left_alone()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_feature_that_was_never_activated_is_left_alone));

        var released = await Unmanager().RunAsync(db, changeLog, "r1", CancellationToken.None);

        released.Should().Be(0);
        seeded.Should().BeEmpty();
    }

    [Fact]
    public async Task A_seed_that_fails_leaves_no_tracked_entities_behind()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_seed_that_fails_leaves_no_tracked_entities_behind));
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a")));
        db.ChangeTracker.Entries().Should().BeEmpty();
        var first = true;
        var run = () => Unmanager(async (_, context) =>
        {
            if (!first) return;
            first = false;
            context.AppliedSnapshotVersions.Add(new AppliedSnapshotVersionEntity { Feature = "stray", Version = 1, Sha = "x", CreatedAtUtc = DateTimeOffset.UtcNow });
            await Task.CompletedTask;
            throw new InvalidOperationException("The rows cannot be written.");
        }).RunAsync(db, changeLog, "r1", CancellationToken.None);

        await run.Should().ThrowAsync<AggregateException>();

        db.ChangeTracker.Entries().Should().BeEmpty("a failed seed leaves nothing in the shared context");
    }

    [Fact]
    public async Task Releasing_a_feature_with_several_versions_seeds_the_active_one_and_stamps_only_that_version()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(Releasing_a_feature_with_several_versions_seeds_the_active_one_and_stamps_only_that_version));
        var store = StoreOn(db);
        var first = await world.CandidateAsync(("Name", "a"));
        await store.ActivateAsync(first);
        await store.ActivateAsync(await world.CandidateAsync(("Name", "b")));
        await store.ActivateAsync(new AppliedSnapshotCandidate("feature-other", new string('o', 64), first.SchemaVersion, first.Document));
        var supersededBefore = (await store.ListVersionsAsync(Feature)).Single(version => version.Version == 1).SupersededAt;
        supersededBefore.Should().NotBeNull();

        var released = await Unmanager().RunAsync(db, changeLog, "r1", CancellationToken.None);

        released.Should().Be(1);
        seeded.Should().ContainSingle().Which.Name.Should().Be("b");
        var versions = await store.ListVersionsAsync(Feature);
        versions.Single(version => version.Version == 1).SupersededAt.Should().Be(supersededBefore, "an older version keeps the time it was superseded");
        versions.Single(version => version.Version == 2).SupersededAt.Should().NotBeNull("the released version is superseded");
        (await store.ListVersionsAsync("feature-other")).Single().SupersededAt.Should().BeNull("another feature is not released");
        (await store.ReadHeadAsync(Feature))!.ReleasedBy.Should().Be("r1");
    }

    [Fact]
    public async Task A_release_clears_a_refusal_and_failing_effects_of_the_version_it_ends()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_release_clears_a_refusal_and_failing_effects_of_the_version_it_ends));
        var store = StoreOn(db);
        await store.ActivateAsync(await world.CandidateAsync(("Name", "a")));
        var other = await world.CandidateAsync(("Name", "b"));
        await store.RecordRefusalAsync(Feature, other.Sha, "provider_in_use", "in use");
        await store.RecordEffectsFailureAsync(Feature, 1, "The effects failed.");

        await Unmanager().RunAsync(db, changeLog, "r1", CancellationToken.None);

        var head = (await store.ReadHeadAsync(Feature))!;
        head.PendingSha.Should().BeNull();
        head.EffectsError.Should().BeNull();
        head.EffectsFailingSince.Should().BeNull();
        head.EffectsDoneVersion.Should().BeNull();
        head.ReleasedBy.Should().Be("r1");
    }
}
