using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Time.Testing;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.AppliedSnapshots;

[Collection("InfrastructureIntegration")]
public sealed class AppliedSnapshotStoreTests : IDisposable
{
    private const string Feature = AppliedSnapshotTestFeature.Key;

    private readonly AppliedSnapshotWorld world = new();
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 11, 12, 8, 0, 0, TimeSpan.Zero));
    private readonly RecordingChangeLog changeLog = new();

    public void Dispose() => world.Dispose();

    private static Task<ReeveDbContext> NewDatabaseAsync(string name) => TestDbContextFactory.CreateAsync(name);

    private static Task<ReeveDbContext> OpenAsync(string name) => TestDbContextFactory.CreateAsync(name, ensureFresh: false);

    private AppliedSnapshotStore StoreOn(ReeveDbContext db) => new(db, changeLog, time);

    private Task<AppliedSnapshotCandidate> CandidateAsync(string name, params (string Key, string? Value)[] more) =>
        world.CandidateAsync([("Name", name), .. more]);

    [Fact]
    public async Task Activating_the_same_content_twice_in_a_row_leaves_one_version()
    {
        await using var db = await NewDatabaseAsync(nameof(Activating_the_same_content_twice_in_a_row_leaves_one_version));
        var store = StoreOn(db);
        var candidate = await CandidateAsync("a");

        var first = await store.ActivateAsync(candidate);
        var second = await store.ActivateAsync(candidate);

        first.Should().Be(new AppliedSnapshotActivation(AppliedSnapshotActivationKind.Activated, 1));
        second.Should().Be(new AppliedSnapshotActivation(AppliedSnapshotActivationKind.AlreadyActive, 1));
        (await store.ListVersionsAsync(Feature)).Should().ContainSingle();
    }

    private async Task ReleaseAsync(ReeveDbContext db, string replica) =>
        await new AppliedSnapshotUnmanager(world.UnmanageTargets((_, _, _) => Task.CompletedTask), time).RunAsync(db, changeLog, replica, CancellationToken.None);

    [Fact]
    public async Task An_activation_on_the_token_of_a_head_that_has_not_changed_is_applied()
    {
        await using var db = await NewDatabaseAsync(nameof(An_activation_on_the_token_of_a_head_that_has_not_changed_is_applied));
        var store = StoreOn(db);
        await store.ActivateAsync(await CandidateAsync("a"));
        await ReleaseAsync(db, "r2");
        var token = AppliedSnapshotEvaluatedHead.Of(await store.ReadHeadAsync(Feature));

        var result = await store.ActivateAsync(await CandidateAsync("b"), evaluated: token);

        result.Should().Be(new AppliedSnapshotActivation(AppliedSnapshotActivationKind.Activated, 2));
    }

    [Fact]
    public async Task An_activation_on_the_token_of_an_active_head_is_refused_when_the_head_was_released_since()
    {
        await using var db = await NewDatabaseAsync(nameof(An_activation_on_the_token_of_an_active_head_is_refused_when_the_head_was_released_since));
        var store = StoreOn(db);
        await store.ActivateAsync(await CandidateAsync("a"));
        var token = AppliedSnapshotEvaluatedHead.Of(await store.ReadHeadAsync(Feature));
        await ReleaseAsync(db, "r2");

        var result = await store.ActivateAsync(await CandidateAsync("b"), evaluated: token);

        result.Kind.Should().Be(AppliedSnapshotActivationKind.HeadChanged);
        var head = (await store.ReadHeadAsync(Feature))!;
        head.ActiveVersion.Should().BeNull();
        head.ReleasedBy.Should().Be("r2");
        (await store.ListVersionsAsync(Feature)).Should().ContainSingle();
    }

    [Fact]
    public async Task An_activation_on_the_token_of_a_released_head_is_refused_when_the_head_was_activated_and_released_again_since()
    {
        await using var db = await NewDatabaseAsync(nameof(An_activation_on_the_token_of_a_released_head_is_refused_when_the_head_was_activated_and_released_again_since));
        var store = StoreOn(db);
        var candidate = await CandidateAsync("a");
        await store.ActivateAsync(candidate);
        await ReleaseAsync(db, "r2");
        var token = AppliedSnapshotEvaluatedHead.Of(await store.ReadHeadAsync(Feature));
        time.Advance(TimeSpan.FromMinutes(1));
        await store.ActivateAsync(candidate);
        time.Advance(TimeSpan.FromMinutes(1));
        await ReleaseAsync(db, "r3");

        var result = await store.ActivateAsync(candidate, evaluated: token);

        result.Kind.Should().Be(AppliedSnapshotActivationKind.HeadChanged);
        (await store.ReadHeadAsync(Feature))!.ReleasedBy.Should().Be("r3");
    }

    [Fact]
    public async Task An_activation_on_the_token_of_a_feature_with_no_head_is_refused_when_another_writer_activated_it_since()
    {
        const string database = nameof(An_activation_on_the_token_of_a_feature_with_no_head_is_refused_when_another_writer_activated_it_since);
        await using var db = await NewDatabaseAsync(database);
        var store = StoreOn(db);
        var token = AppliedSnapshotEvaluatedHead.Of(await store.ReadHeadAsync(Feature));
        await using var other = await OpenAsync(database);
        await StoreOn(other).ActivateAsync(await CandidateAsync("a"));

        var result = await store.ActivateAsync(await CandidateAsync("b"), evaluated: token);

        result.Kind.Should().Be(AppliedSnapshotActivationKind.HeadChanged);
        (await store.ListVersionsAsync(Feature)).Should().ContainSingle();
    }

    [Fact]
    public async Task Activating_the_same_content_concurrently_leaves_one_version()
    {
        await using var db = await NewDatabaseAsync(nameof(Activating_the_same_content_concurrently_leaves_one_version));
        const string database = nameof(Activating_the_same_content_concurrently_leaves_one_version);
        var candidate = await CandidateAsync("a");

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var replica = await OpenAsync(database);
            return await StoreOn(replica).ActivateAsync(candidate);
        }));

        outcomes.Count(outcome => outcome.Kind == AppliedSnapshotActivationKind.Activated).Should().Be(1);
        outcomes.Select(outcome => outcome.Version).Distinct().Should().Equal(1);
        await using var verify = await OpenAsync(database);
        (await StoreOn(verify).ListVersionsAsync(Feature)).Should().ContainSingle();
    }

    [Fact]
    public async Task Activating_two_different_contents_concurrently_gives_them_consecutive_versions_and_supersedes_the_first()
    {
        await using var db = await NewDatabaseAsync(nameof(Activating_two_different_contents_concurrently_gives_them_consecutive_versions_and_supersedes_the_first));
        const string database = nameof(Activating_two_different_contents_concurrently_gives_them_consecutive_versions_and_supersedes_the_first);
        var a = await CandidateAsync("a");
        var b = await CandidateAsync("b");

        await Task.WhenAll(new[] { a, b }.Select(async candidate =>
        {
            await using var replica = await OpenAsync(database);
            await StoreOn(replica).ActivateAsync(candidate);
        }));

        await using var verify = await OpenAsync(database);
        var store = StoreOn(verify);
        var versions = await store.ListVersionsAsync(Feature);
        versions.Select(version => version.Version).Should().Equal(1, 2);
        versions.Select(version => version.Sha).Should().BeEquivalentTo([a.Sha, b.Sha]);
        versions[0].SupersededAt.Should().NotBeNull();
        versions[1].SupersededAt.Should().BeNull();
        (await store.ReadHeadAsync(Feature))!.ActiveVersion.Should().Be(2);
    }

    [Fact]
    public async Task Returning_to_earlier_content_appends_a_new_version_that_carries_the_old_sha()
    {
        await using var db = await NewDatabaseAsync(nameof(Returning_to_earlier_content_appends_a_new_version_that_carries_the_old_sha));
        var store = StoreOn(db);
        var a = await CandidateAsync("a");
        await store.ActivateAsync(a);
        await store.ActivateAsync(await CandidateAsync("b"));

        var back = await store.ActivateAsync(a);

        back.Should().Be(new AppliedSnapshotActivation(AppliedSnapshotActivationKind.Activated, 3));
        var versions = await store.ListVersionsAsync(Feature);
        versions.Select(version => version.Version).Should().Equal(1, 2, 3);
        versions[2].Sha.Should().Be(versions[0].Sha);
        versions.Select(version => version.SupersededAt is null).Should().Equal(false, false, true);
        (await store.ReadHeadAsync(Feature))!.ActiveSha.Should().Be(a.Sha);
    }

    [Fact]
    public async Task A_version_number_is_never_reused_after_retention_deleted_older_versions()
    {
        await using var db = await NewDatabaseAsync(nameof(A_version_number_is_never_reused_after_retention_deleted_older_versions));
        var store = StoreOn(db);
        await store.ActivateAsync(await CandidateAsync("a"));
        await store.ActivateAsync(await CandidateAsync("b"));
        await db.Database.ExecuteSqlAsync($"DELETE FROM core.applied_snapshot_versions WHERE feature = {Feature} AND version = 1");

        var next = await store.ActivateAsync(await CandidateAsync("c"));

        next.Version.Should().Be(3);
    }

    [Fact]
    public async Task A_refused_declaration_creates_no_version_and_records_its_reason_and_since_time()
    {
        await using var db = await NewDatabaseAsync(nameof(A_refused_declaration_creates_no_version_and_records_its_reason_and_since_time));
        var store = StoreOn(db);
        var candidate = await CandidateAsync("a");

        var head = await store.RecordRefusalAsync(Feature, candidate.Sha, "provider_in_use", "A workload still runs on the provider.");

        head.ActiveVersion.Should().BeNull();
        head.PendingSha.Should().Be(candidate.Sha);
        head.PendingCode.Should().Be("provider_in_use");
        head.PendingReason.Should().Be("A workload still runs on the provider.");
        head.PendingSince.Should().Be(time.GetUtcNow());
        (await store.ListVersionsAsync(Feature)).Should().BeEmpty();
        changeLog.Appended.Should().BeEmpty("a pending declaration changes nothing a replica installs");
    }

    [Fact]
    public async Task The_pending_since_time_survives_a_change_of_reason_and_code_of_the_same_declaration_and_restarts_with_another_declaration()
    {
        await using var db = await NewDatabaseAsync(nameof(The_pending_since_time_survives_a_change_of_reason_and_code_of_the_same_declaration_and_restarts_with_another_declaration));
        var store = StoreOn(db);
        var candidate = await CandidateAsync("a");
        var other = await CandidateAsync("b");
        var first = time.GetUtcNow();
        await store.RecordRefusalAsync(Feature, candidate.Sha, "provider_in_use", "in use");

        time.Advance(TimeSpan.FromMinutes(10));
        var same = await store.RecordRefusalAsync(Feature, candidate.Sha, "provider_in_use", "in use");
        time.Advance(TimeSpan.FromMinutes(1));
        var recoded = await store.RecordRefusalAsync(Feature, candidate.Sha, "fleet_not_agreed", "Replica r2 has no status report yet");
        time.Advance(TimeSpan.FromMinutes(1));
        var another = await store.RecordRefusalAsync(Feature, other.Sha, "fleet_not_agreed", "Replica r2 has no status report yet");

        same.PendingSince.Should().Be(first);
        recoded.PendingSince.Should().Be(first, "the same declaration has been blocked the whole time, whoever blocks it");
        recoded.PendingCode.Should().Be("fleet_not_agreed");
        recoded.PendingReason.Should().Be("Replica r2 has no status report yet");
        another.PendingSince.Should().Be(time.GetUtcNow());
    }

    [Fact]
    public async Task A_change_of_blocker_code_of_the_same_declaration_is_stored_with_the_time_it_began()
    {
        await using var db = await NewDatabaseAsync(nameof(A_change_of_blocker_code_of_the_same_declaration_is_stored_with_the_time_it_began));
        var store = StoreOn(db);
        var candidate = await CandidateAsync("a");
        var first = time.GetUtcNow();
        await store.RecordRefusalAsync(Feature, candidate.Sha, "provider_in_use", "in use");
        time.Advance(TimeSpan.FromMinutes(20));
        await store.RecordRefusalAsync(Feature, candidate.Sha, "fleet_not_agreed", "Replica r2 has no status report yet");

        var head = (await store.ReadHeadAsync(Feature))!;

        head.PendingSince.Should().Be(first);
        head.PendingCode.Should().Be("fleet_not_agreed");
    }

    [Fact]
    public async Task An_activation_clears_the_pending_status()
    {
        await using var db = await NewDatabaseAsync(nameof(An_activation_clears_the_pending_status));
        var store = StoreOn(db);
        var candidate = await CandidateAsync("a");
        await store.RecordRefusalAsync(Feature, candidate.Sha, "provider_in_use", "in use");

        await store.ActivateAsync(candidate);

        var head = (await store.ReadHeadAsync(Feature))!;
        head.PendingSha.Should().BeNull();
        head.PendingReason.Should().BeNull();
        head.PendingSince.Should().BeNull();
        head.ActiveVersion.Should().Be(1);
    }

    [Fact]
    public async Task The_declaration_that_is_already_active_cannot_be_recorded_as_pending()
    {
        await using var db = await NewDatabaseAsync(nameof(The_declaration_that_is_already_active_cannot_be_recorded_as_pending));
        var store = StoreOn(db);
        var candidate = await CandidateAsync("a");
        await store.ActivateAsync(candidate);

        var record = () => store.RecordRefusalAsync(Feature, candidate.Sha, "provider_in_use", "in use");

        await record.Should().ThrowAsync<InvalidOperationException>();
        (await store.ReadHeadAsync(Feature))!.PendingSha.Should().BeNull();
    }

    [Fact]
    public async Task A_refusal_with_the_same_code_and_other_text_updates_the_text_and_keeps_the_since_time()
    {
        await using var db = await NewDatabaseAsync(nameof(A_refusal_with_the_same_code_and_other_text_updates_the_text_and_keeps_the_since_time));
        var store = StoreOn(db);
        var candidate = await CandidateAsync("a");
        var first = time.GetUtcNow();
        await store.RecordRefusalAsync(Feature, candidate.Sha, "provider_in_use", "in use by 2 workloads");

        time.Advance(TimeSpan.FromMinutes(10));
        var head = await store.RecordRefusalAsync(Feature, candidate.Sha, "provider_in_use", "in use by 1 workload");

        head.PendingReason.Should().Be("in use by 1 workload");
        head.PendingSince.Should().Be(first);
        (await store.ReadHeadAsync(Feature))!.PendingReason.Should().Be("in use by 1 workload");
    }

    [Fact]
    public async Task A_pending_reason_is_cleared_by_clearing_the_refusal()
    {
        await using var db = await NewDatabaseAsync(nameof(A_pending_reason_is_cleared_by_clearing_the_refusal));
        var store = StoreOn(db);
        var a = await CandidateAsync("a");
        var b = await CandidateAsync("b");
        await store.ActivateAsync(a);
        await store.RecordRefusalAsync(Feature, b.Sha, "provider_in_use", "in use");

        await store.ClearRefusalAsync(Feature);

        var head = (await store.ReadHeadAsync(Feature))!;
        head.PendingSha.Should().BeNull();
        head.PendingCode.Should().BeNull();
        head.PendingReason.Should().BeNull();
        head.PendingSince.Should().BeNull();
        head.ActiveSha.Should().Be(a.Sha);
    }

    [Fact]
    public async Task Activating_the_content_that_is_already_active_changes_nothing_in_the_head()
    {
        await using var db = await NewDatabaseAsync(nameof(Activating_the_content_that_is_already_active_changes_nothing_in_the_head));
        var store = StoreOn(db);
        var a = await CandidateAsync("a");
        var b = await CandidateAsync("b");
        await store.ActivateAsync(a);
        await store.RecordRefusalAsync(Feature, b.Sha, "provider_in_use", "in use");
        var before = await store.ReadHeadAsync(Feature);

        var again = await store.ActivateAsync(a);

        again.Kind.Should().Be(AppliedSnapshotActivationKind.AlreadyActive);
        (await store.ReadHeadAsync(Feature)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task Failing_effects_are_recorded_apart_from_a_refusal_and_neither_clears_the_other()
    {
        await using var db = await NewDatabaseAsync(nameof(Failing_effects_are_recorded_apart_from_a_refusal_and_neither_clears_the_other));
        var store = StoreOn(db);
        var a = await CandidateAsync("a");
        var b = await CandidateAsync("b");
        await store.ActivateAsync(a);
        await store.RecordRefusalAsync(Feature, b.Sha, "provider_in_use", "in use");
        var failedAt = time.GetUtcNow();

        await store.RecordEffectsFailureAsync(Feature, 1, "The effects failed.");

        var both = (await store.ReadHeadAsync(Feature))!;
        both.PendingSha.Should().Be(b.Sha);
        both.PendingCode.Should().Be("provider_in_use");
        both.EffectsError.Should().Be("The effects failed.");
        both.EffectsFailingSince.Should().Be(failedAt);

        await store.ClearRefusalAsync(Feature);
        var effectsOnly = (await store.ReadHeadAsync(Feature))!;
        effectsOnly.PendingSha.Should().BeNull();
        effectsOnly.EffectsError.Should().Be("The effects failed.");

        await store.RecordRefusalAsync(Feature, b.Sha, "provider_in_use", "in use");
        await store.MarkEffectsDoneAsync(Feature, 1);
        var refusalOnly = (await store.ReadHeadAsync(Feature))!;
        refusalOnly.EffectsError.Should().BeNull();
        refusalOnly.EffectsFailingSince.Should().BeNull();
        refusalOnly.EffectsDoneVersion.Should().Be(1);
        refusalOnly.PendingSha.Should().Be(b.Sha);
    }

    [Fact]
    public async Task Effects_that_keep_failing_keep_the_time_they_began_to_fail_and_take_the_latest_error()
    {
        await using var db = await NewDatabaseAsync(nameof(Effects_that_keep_failing_keep_the_time_they_began_to_fail_and_take_the_latest_error));
        var store = StoreOn(db);
        await store.ActivateAsync(await CandidateAsync("a"));
        var first = time.GetUtcNow();
        await store.RecordEffectsFailureAsync(Feature, 1, "first error");

        time.Advance(TimeSpan.FromMinutes(10));
        await store.RecordEffectsFailureAsync(Feature, 1, "second error");

        var head = (await store.ReadHeadAsync(Feature))!;
        head.EffectsError.Should().Be("second error");
        head.EffectsFailingSince.Should().Be(first);
    }

    [Fact]
    public async Task A_failure_of_the_effects_of_a_version_that_is_not_active_is_not_recorded()
    {
        await using var db = await NewDatabaseAsync(nameof(A_failure_of_the_effects_of_a_version_that_is_not_active_is_not_recorded));
        var store = StoreOn(db);
        await store.ActivateAsync(await CandidateAsync("a"));
        await store.ActivateAsync(await CandidateAsync("b"));

        await store.RecordEffectsFailureAsync(Feature, 1, "late failure of the first version");

        (await store.ReadHeadAsync(Feature))!.EffectsError.Should().BeNull();
    }

    [Fact]
    public async Task An_activation_clears_the_failing_effects_of_the_version_it_replaces_and_the_release_fact()
    {
        await using var db = await NewDatabaseAsync(nameof(An_activation_clears_the_failing_effects_of_the_version_it_replaces_and_the_release_fact));
        var store = StoreOn(db);
        await store.ActivateAsync(await CandidateAsync("a"));
        await store.RecordEffectsFailureAsync(Feature, 1, "The effects failed.");
        await using (var released = await OpenAsync(nameof(An_activation_clears_the_failing_effects_of_the_version_it_replaces_and_the_release_fact)))
        {
            await released.Database.ExecuteSqlAsync(
                $"UPDATE core.applied_snapshot_heads SET released_by = 'r2', released_at_utc = {time.GetUtcNow()} WHERE feature = {Feature}");
        }

        await store.ActivateAsync(await CandidateAsync("b"));

        var head = (await store.ReadHeadAsync(Feature))!;
        head.EffectsError.Should().BeNull();
        head.EffectsFailingSince.Should().BeNull();
        head.ReleasedBy.Should().BeNull();
        head.ReleasedAt.Should().BeNull();
    }

    [Fact]
    public async Task A_refusal_keeps_the_time_it_began_when_only_the_text_of_the_blocker_changes_under_the_same_code()
    {
        await using var db = await NewDatabaseAsync(nameof(A_refusal_keeps_the_time_it_began_when_only_the_text_of_the_blocker_changes_under_the_same_code));
        var store = StoreOn(db);
        var candidate = await CandidateAsync("a");
        var first = time.GetUtcNow();
        await store.RecordRefusalAsync(Feature, candidate.Sha, "fleet_not_agreed", "Replica r2 stopped declaring the feature and has not rejoined yet.");

        time.Advance(TimeSpan.FromMinutes(20));
        var head = await store.RecordRefusalAsync(Feature, candidate.Sha, "fleet_not_agreed", "Replica r2 does not declare snapshot-test.");

        head.PendingSince.Should().Be(first);
    }

    [Fact]
    public async Task Activations_that_queue_behind_a_held_head_row_still_number_consecutively()
    {
        const string database = nameof(Activations_that_queue_behind_a_held_head_row_still_number_consecutively);
        await using var db = await NewDatabaseAsync(database);
        var a = await CandidateAsync("a");
        var b = await CandidateAsync("b");
        var c = await CandidateAsync("c");
        await StoreOn(db).ActivateAsync(a);
        await using var holder = await OpenAsync(database);
        await using var hold = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlAsync($"SELECT 1 FROM core.applied_snapshot_heads WHERE feature = {Feature} FOR UPDATE");

        var writers = new[] { b, c }.Select(async candidate =>
        {
            await using var replica = await OpenAsync(database);
            return await StoreOn(replica).ActivateAsync(candidate);
        }).ToArray();
        await hold.CommitAsync();
        var outcomes = await Task.WhenAll(writers);

        outcomes.Select(outcome => outcome.Version).Order().Should().Equal(2, 3);
        await using var verify = await OpenAsync(database);
        (await StoreOn(verify).ListVersionsAsync(Feature)).Select(version => version.Version).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task An_activation_appends_one_change_entry_in_its_own_transaction_and_a_repeat_appends_none()
    {
        await using var db = await NewDatabaseAsync(nameof(An_activation_appends_one_change_entry_in_its_own_transaction_and_a_repeat_appends_none));
        changeLog.Watch(db);
        var store = StoreOn(db);
        var candidate = await CandidateAsync("a");

        await store.ActivateAsync(candidate);
        await store.ActivateAsync(candidate);

        changeLog.Appended.Should().Equal([new ChangeEntry(AppliedSnapshotReconciler.Type, Feature)]);
        changeLog.AppendedInOpenTransaction.Should().BeTrue("the entry and the version commit or vanish together");
    }

    [Fact]
    public async Task An_activation_whose_transaction_cannot_begin_writes_nothing()
    {
        await using var db = await NewDatabaseAsync(nameof(An_activation_whose_transaction_cannot_begin_writes_nothing));
        const string database = nameof(An_activation_whose_transaction_cannot_begin_writes_nothing);
        var store = StoreOn(db);
        var candidate = await CandidateAsync("a");

        var activate = () => store.ActivateAsync(candidate, (_, _) => throw new InvalidOperationException("The owner no longer holds the key."));

        await activate.Should().ThrowAsync<InvalidOperationException>();
        await using var verify = await OpenAsync(database);
        (await StoreOn(verify).ReadHeadAsync(Feature)).Should().BeNull();
        (await StoreOn(verify).ListVersionsAsync(Feature)).Should().BeEmpty();
        changeLog.Appended.Should().BeEmpty();
    }

    [Fact]
    public async Task The_effects_marker_names_the_version_whose_effects_ran_and_a_new_activation_leaves_it_behind()
    {
        await using var db = await NewDatabaseAsync(nameof(The_effects_marker_names_the_version_whose_effects_ran_and_a_new_activation_leaves_it_behind));
        var store = StoreOn(db);
        await store.ActivateAsync(await CandidateAsync("a"));
        (await store.ReadHeadAsync(Feature))!.EffectsDoneVersion.Should().BeNull();

        await store.MarkEffectsDoneAsync(Feature, 1);
        (await store.ReadHeadAsync(Feature))!.EffectsDoneVersion.Should().Be(1);
        await store.ActivateAsync(await CandidateAsync("b"));

        var head = (await store.ReadHeadAsync(Feature))!;
        head.ActiveVersion.Should().Be(2);
        head.EffectsDoneVersion.Should().Be(1, "the effects of version 2 have not run");
    }

    [Fact]
    public async Task An_inline_secret_is_stored_protected_and_a_reference_is_stored_as_a_reference()
    {
        await using var db = await NewDatabaseAsync(nameof(An_inline_secret_is_stored_protected_and_a_reference_is_stored_as_a_reference));
        var store = StoreOn(db);
        var candidate = await CandidateAsync("a", ("Token", "inline-secret-value"), ("Endpoints:0:Url", "https://a.example"),
            ("Endpoints:0:Password_REF", "vault:kv/app#password"));

        await store.ActivateAsync(candidate);

        var stored = (await store.ListVersionsAsync(Feature)).Single().Document;
        stored.Should().NotContain("inline-secret-value");
        stored.Should().Contain("vault:kv/app#password");
    }

    [Fact]
    public async Task A_changed_inline_secret_is_a_new_version_and_a_rotated_reference_target_is_not()
    {
        await using var db = await NewDatabaseAsync(nameof(A_changed_inline_secret_is_a_new_version_and_a_rotated_reference_target_is_not));
        var store = StoreOn(db);
        world.Resolver.Values["vault:kv/app#token"] = "first-secret-value";
        var byReference = await CandidateAsync("a", ("Token_REF", "vault:kv/app#token"));
        await store.ActivateAsync(byReference);

        world.Resolver.Values["vault:kv/app#token"] = "rotated-secret-value";
        var afterRotation = await store.ActivateAsync(await CandidateAsync("a", ("Token_REF", "vault:kv/app#token")));
        var inlineOne = await store.ActivateAsync(await CandidateAsync("a", ("Token", "inline-secret-one")));
        var inlineTwo = await store.ActivateAsync(await CandidateAsync("a", ("Token", "inline-secret-two")));

        afterRotation.Kind.Should().Be(AppliedSnapshotActivationKind.AlreadyActive);
        inlineOne.Version.Should().Be(2);
        inlineTwo.Version.Should().Be(3);
    }

    private sealed class RecordingChangeLog : IChangeLog
    {
        private ReeveDbContext? watched;

        public List<ChangeEntry> Appended { get; } = [];

        public bool AppendedInOpenTransaction { get; private set; }

        public void Watch(ReeveDbContext db) => watched = db;

        public Task<long> AppendAsync(DbTransaction transaction, IReadOnlyCollection<ChangeEntry> entries, CancellationToken cancellationToken)
        {
            Appended.AddRange(entries);
            AppendedInOpenTransaction = watched?.Database.CurrentTransaction?.GetDbTransaction() == transaction;
            return Task.FromResult((long)Appended.Count);
        }
    }
}
