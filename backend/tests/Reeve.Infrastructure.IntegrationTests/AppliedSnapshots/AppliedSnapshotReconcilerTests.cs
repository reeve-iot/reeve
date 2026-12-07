using System.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Npgsql;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.AppliedSnapshots;

[Collection("InfrastructureIntegration")]
public sealed class AppliedSnapshotReconcilerTests : IDisposable
{
    private const string Feature = AppliedSnapshotTestFeature.Key;

    private readonly AppliedSnapshotWorld world = new();
    private readonly ManagedConfigurationReporter reporter = new(TimeProvider.System);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(7);

    private readonly AppliedSnapshotIssues issues;

    public AppliedSnapshotReconcilerTests() => issues = new AppliedSnapshotIssues(reporter);

    public void Dispose() => world.Dispose();

    private static AppliedSnapshotStore StoreOn(ReeveDbContext db) =>
        new(db, Substitute.For<IChangeLog>(), TimeProvider.System);

    private async Task<(AppliedSnapshotState State, ReconcileResult Result)> ReconcileAsync(
        ReeveDbContext source, IReadOnlyList<IAppliedSnapshotLoader>? loaders = null, TimeSpan? budget = null)
    {
        await using var connection = new NpgsqlConnection(source.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await using var services = ReconcileTestServices.Create();
        var contexts = new ReconcileDbContextFactory(Options.Create(new ClusterOptions { ReconcileTimeout = TimeSpan.FromSeconds(30) }), services);
        var reconciler = new AppliedSnapshotReconciler(
            contexts, loaders ?? world.Loaders(), issues, NullLogger<AppliedSnapshotReconciler>.Instance,
            new AppliedSnapshotBudget(budget ?? Budget), world.Time);
        var context = new ReconcileContext(AppliedSnapshotReconciler.Type, 0, 1, 1, true, null, null, transaction, _ => throw new NotSupportedException());
        var result = await reconciler.ReconcileAsync(context, CancellationToken.None);
        return ((AppliedSnapshotState)result.State, result);
    }

    private static async Task PublishAsync(ReconcileResult result)
    {
        var generation = Substitute.For<IGeneration>();
        generation.TryActivate(Arg.Any<string>(), Arg.Do<Action>(install => install())).Returns(true);
        await result.Deferred!(generation, CancellationToken.None);
    }

    [Fact]
    public async Task The_active_version_is_installed_with_inline_file_and_reference_secrets_resolved_and_redacted()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(The_active_version_is_installed_with_inline_file_and_reference_secrets_resolved_and_redacted));
        var path = world.SecretFile("file-secret-value\n");
        world.Resolver.Values["vault:kv/app#password"] = "vault-secret-value";
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a"), ("Limit", "5"), ("Token", "inline-secret-value"),
            ("Endpoints:0:Url", "https://a.example"), ("Endpoints:0:Password_FILE", path),
            ("Endpoints:1:Url", "https://b.example"), ("Endpoints:1:Password_REF", "vault:kv/app#password")));

        var (state, _) = await ReconcileAsync(db);

        var installed = state.Features[Feature];
        installed.Version.Should().Be(1);
        installed.Unresolved.Should().BeEmpty();
        var config = installed.Record.Should().BeOfType<AppliedSnapshotTestConfig>().Subject;
        config.Name.Should().Be("a");
        config.Limit.Should().Be(5);
        config.Token.Should().Be("inline-secret-value");
        config.Endpoints!.Select(endpoint => (endpoint.Url, endpoint.Password)).Should().Equal(
            ("https://a.example", "file-secret-value"), ("https://b.example", "vault-secret-value"));
        world.Secrets.Mask("a inline-secret-value b file-secret-value c vault-secret-value d")
            .Should().NotContain("inline-secret-value").And.NotContain("file-secret-value").And.NotContain("vault-secret-value");
    }

    [Fact]
    public async Task A_reference_that_does_not_resolve_leaves_the_feature_unserved_and_names_field_and_reference_only()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_reference_that_does_not_resolve_leaves_the_feature_unserved_and_names_field_and_reference_only));
        world.Resolver.Values["vault:kv/app#known"] = "known-secret-value";
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a"), ("Token", "inline-secret-value"),
            ("Endpoints:0:Url", "https://a.example"), ("Endpoints:0:Password_REF", "vault:kv/app#known"),
            ("Endpoints:1:Url", "https://b.example"), ("Endpoints:1:Password_REF", "vault:kv/app#absent")));

        var (state, result) = await ReconcileAsync(db);
        await PublishAsync(result);

        var installed = state.Features[Feature];
        installed.Record.Should().BeNull();
        installed.Unresolved.Should().Equal(new UnresolvedSnapshotReference("Endpoints:1:Password", "vault:kv/app#absent"));
        var open = reporter.Open.Should().ContainSingle().Subject;
        open.Feature.Should().Be(Feature);
        open.Reason.Should().Contain("Endpoints:1:Password").And.Contain("vault:kv/app#absent")
            .And.NotContain("known-secret-value").And.NotContain("inline-secret-value");
    }

    [Fact]
    public async Task The_invalid_report_clears_when_the_reference_resolves_at_the_next_pass()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(The_invalid_report_clears_when_the_reference_resolves_at_the_next_pass));
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a"), ("Token_REF", "vault:kv/app#late")));
        var (_, first) = await ReconcileAsync(db);
        await PublishAsync(first);
        reporter.Open.Should().ContainSingle();

        world.Resolver.Values["vault:kv/app#late"] = "late-secret-value";
        var (state, second) = await ReconcileAsync(db);
        await PublishAsync(second);

        ((AppliedSnapshotTestConfig)state.Features[Feature].Record!).Token.Should().Be("late-secret-value");
        reporter.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task A_feature_that_was_never_activated_has_no_installed_snapshot()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_feature_that_was_never_activated_has_no_installed_snapshot));
        await StoreOn(db).RecordRefusalAsync(Feature, new string('a', 64), "provider_in_use", "in use");

        var (state, _) = await ReconcileAsync(db);

        state.Features.Should().BeEmpty("version 0 is answered from the feature's rows, not from a snapshot");
    }

    [Fact]
    public async Task A_snapshot_of_a_feature_this_build_does_not_know_is_left_alone()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_snapshot_of_a_feature_this_build_does_not_know_is_left_alone));
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a")));

        var (state, result) = await ReconcileAsync(db, loaders: []);
        await PublishAsync(result);

        state.Features.Should().BeEmpty();
        reporter.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task An_inline_secret_that_cannot_be_unprotected_leaves_the_feature_unserved_without_echoing_anything()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(An_inline_secret_that_cannot_be_unprotected_leaves_the_feature_unserved_without_echoing_anything));
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a"), ("Token", "inline-secret-value")));
        await db.Database.ExecuteSqlAsync(
            $"UPDATE core.applied_snapshot_versions SET document = jsonb_set(document, '{{config,Token_PROTECTED}}', '\"not-a-protected-payload\"')");

        var (state, result) = await ReconcileAsync(db);
        await PublishAsync(result);

        var installed = state.Features[Feature];
        installed.Record.Should().BeNull();
        installed.Problem.Should().Contain("Token").And.NotContain("not-a-protected-payload");
        reporter.Open.Should().ContainSingle().Which.Reason.Should().Contain("Token").And.NotContain("inline-secret-value");
    }

    [Fact]
    public async Task A_snapshot_written_under_a_newer_schema_than_this_build_reads_is_not_served()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_snapshot_written_under_a_newer_schema_than_this_build_reads_is_not_served));
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a")));
        await db.Database.ExecuteSqlAsync(
            $"UPDATE core.applied_snapshot_versions SET document = jsonb_set(document, '{{schema}}', '99')");

        var (state, _) = await ReconcileAsync(db);

        state.Features[Feature].Record.Should().BeNull();
        state.Features[Feature].Problem.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task The_installed_snapshot_follows_the_active_pointer()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(The_installed_snapshot_follows_the_active_pointer));
        var store = StoreOn(db);
        var a = await world.CandidateAsync(("Name", "a"));
        await store.ActivateAsync(a);
        await store.ActivateAsync(await world.CandidateAsync(("Name", "b")));
        await store.ActivateAsync(a);

        var (state, _) = await ReconcileAsync(db);

        state.Features[Feature].Version.Should().Be(3);
        state.Features[Feature].Sha.Should().Be(a.Sha);
        ((AppliedSnapshotTestConfig)state.Features[Feature].Record!).Name.Should().Be("a");
    }

    [Fact]
    public async Task Loaders_whose_references_hang_share_one_deadline_and_the_reconcile_neither_throws_nor_waits_twice()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(Loaders_whose_references_hang_share_one_deadline_and_the_reconcile_neither_throws_nor_waits_twice));
        world.Resolver.Hanging.Add("vault:kv/app#down");
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a"), ("Token_REF", "vault:kv/app#down")));
        var loaders = world.Loaders().Concat(world.Loaders()).ToArray();

        var reconcile = ReconcileAsync(db, loaders);
        await world.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        await world.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        world.Time.Advance(Budget);
        var (state, _) = await reconcile;

        state.Features[Feature].Record.Should().BeNull();
        state.Features[Feature].Unresolved.Should().ContainSingle().Which.Field.Should().Be("Token");
    }

    [Fact]
    public async Task The_change_hook_runs_once_per_installed_version_when_the_generation_is_published()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(The_change_hook_runs_once_per_installed_version_when_the_generation_is_published));
        var store = StoreOn(db);
        var loaders = world.Loaders();
        await store.ActivateAsync(await world.CandidateAsync(("Name", "a")));
        var reconciler = ReconcilerOver(db, loaders);

        await PublishAsync(reconciler, await ReconcileOnceAsync(db, reconciler));
        await PublishAsync(reconciler, await ReconcileOnceAsync(db, reconciler));
        await store.ActivateAsync(await world.CandidateAsync(("Name", "b")));
        await PublishAsync(reconciler, await ReconcileOnceAsync(db, reconciler));

        world.Feature.Changes.Should().Equal("a", "b");
    }

    [Fact]
    public async Task A_failing_change_hook_is_retried_on_the_next_publication_and_does_not_fail_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_failing_change_hook_is_retried_on_the_next_publication_and_does_not_fail_it));
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a")));
        var attempts = 0;
        world.Feature.OnChanged = _ => ++attempts == 1 ? throw new InvalidOperationException("The hook failed.") : Task.CompletedTask;
        var reconciler = ReconcilerOver(db, world.Loaders());

        await PublishAsync(reconciler, await ReconcileOnceAsync(db, reconciler));
        await PublishAsync(reconciler, await ReconcileOnceAsync(db, reconciler));

        attempts.Should().Be(2);
    }

    [Fact]
    public async Task A_reconcile_pokes_the_signal_that_wakes_the_recovery_loop()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_reconcile_pokes_the_signal_that_wakes_the_recovery_loop));
        var signal = new AppliedSnapshotSignal();
        var reconciler = ReconcilerOver(db, world.Loaders(), signal);

        await ReconcileOnceAsync(db, reconciler);

        await signal.WaitAsync(TimeSpan.FromMinutes(5), world.Time, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_budget_shorter_than_the_default_cuts_a_hanging_reference_once_it_has_elapsed()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_budget_shorter_than_the_default_cuts_a_hanging_reference_once_it_has_elapsed));
        world.Resolver.Hanging.Add("vault:kv/app#down");
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a"), ("Token_REF", "vault:kv/app#down")));
        var budget = TimeSpan.FromSeconds(3);

        var reconcile = ReconcileAsync(db, budget: budget);
        await world.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        world.Time.Advance(budget);
        var (state, _) = await reconcile.WaitAsync(TimeSpan.FromSeconds(10));

        state.Features[Feature].Unresolved.Should().ContainSingle().Which.Field.Should().Be("Token");
    }

    [Fact]
    public async Task A_budget_runs_on_the_clock_the_reconciler_is_given_not_on_the_wall_clock()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_budget_runs_on_the_clock_the_reconciler_is_given_not_on_the_wall_clock));
        world.Resolver.Hanging.Add("vault:kv/app#down");
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a"), ("Token_REF", "vault:kv/app#down")));
        var budget = TimeSpan.FromHours(1);

        var reconcile = ReconcileAsync(db, budget: budget);
        await world.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        world.Time.Advance(budget);
        var (state, _) = await reconcile.WaitAsync(TimeSpan.FromSeconds(10));

        state.Features[Feature].Unresolved.Should().ContainSingle().Which.Field.Should().Be("Token");
    }

    [Fact]
    public async Task A_snapshot_installed_for_a_feature_without_a_loader_is_skipped_while_the_others_are_announced()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_snapshot_installed_for_a_feature_without_a_loader_is_skipped_while_the_others_are_announced));
        var reconciler = ReconcilerOver(db, world.Loaders());
        var state = new AppliedSnapshotState(new Dictionary<string, InstalledSnapshot>
        {
            ["feature-ghost"] = new("feature-ghost", 1, new string('g', 64), new object(), [], null),
            [Feature] = new(Feature, 1, new string('a', 64), AppliedSnapshotTestFeature.VersionZero, [], null),
        });

        await PublishAsync(reconciler.ResultOf(state));

        world.Feature.Changes.Should().Equal(AppliedSnapshotTestFeature.VersionZero.Name);
    }

    private async Task<AppliedSnapshotState> ReconcileWithFaultingLoaderAsync(string database, Func<Exception> fault, CancellationToken cancellationToken)
    {
        await using var db = await TestDbContextFactory.CreateAsync(database);
        await StoreOn(db).ActivateAsync(await world.CandidateAsync(("Name", "a")), cancellationToken: cancellationToken);
        var reconciler = ReconcilerOver(db, [new FaultingLoader(fault)]);
        var result = await ReconcileOnceAsync(db, reconciler, cancellationToken);
        return (AppliedSnapshotState)result.State;
    }

    [Fact]
    public async Task A_loader_that_fails_leaves_its_feature_unserved_with_a_problem_and_does_not_fail_the_reconcile()
    {
        var state = await ReconcileWithFaultingLoaderAsync(nameof(A_loader_that_fails_leaves_its_feature_unserved_with_a_problem_and_does_not_fail_the_reconcile),
            () => new InvalidOperationException("The loader failed."), CancellationToken.None);

        state.Features[Feature].Record.Should().BeNull();
        state.Features[Feature].Problem.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_load_that_is_cut_by_its_deadline_leaves_its_feature_unserved_when_the_caller_did_not_cancel()
    {
        var state = await ReconcileWithFaultingLoaderAsync(nameof(A_load_that_is_cut_by_its_deadline_leaves_its_feature_unserved_when_the_caller_did_not_cancel),
            () => new OperationCanceledException("The deadline passed."), CancellationToken.None);

        state.Features[Feature].Record.Should().BeNull();
        state.Features[Feature].Problem.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_loader_that_fails_for_a_reason_other_than_the_cancellation_leaves_its_feature_unserved_even_when_the_caller_cancelled_meanwhile()
    {
        using var cancelled = new CancellationTokenSource();

        var state = await ReconcileWithFaultingLoaderAsync(
            nameof(A_loader_that_fails_for_a_reason_other_than_the_cancellation_leaves_its_feature_unserved_even_when_the_caller_cancelled_meanwhile),
            () =>
            {
                cancelled.Cancel();
                return new InvalidOperationException("The loader failed.");
            },
            cancelled.Token);

        state.Features[Feature].Record.Should().BeNull();
        state.Features[Feature].Problem.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_load_cancelled_by_the_caller_cancels_the_reconcile()
    {
        using var cancelled = new CancellationTokenSource();

        var reconcile = () => ReconcileWithFaultingLoaderAsync(nameof(A_load_cancelled_by_the_caller_cancels_the_reconcile),
            () =>
            {
                cancelled.Cancel();
                return new OperationCanceledException(cancelled.Token);
            },
            cancelled.Token);

        await reconcile.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class FaultingLoader(Func<Exception> fault) : IAppliedSnapshotLoader
    {
        public string Feature => AppliedSnapshotTestFeature.Key;

        public Task<InstalledSnapshot> LoadAsync(int version, string sha, string document, CancellationToken cancellationToken) => throw fault();

        public Task<InstalledSnapshot> LoadAsync(int version, string sha, string document, CancellationToken deadline, CancellationToken cancellationToken) =>
            throw fault();

        public Task ChangedAsync(InstalledSnapshot installed, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private AppliedSnapshotReconciler ReconcilerOver(ReeveDbContext source, IReadOnlyList<IAppliedSnapshotLoader> loaders, AppliedSnapshotSignal? signal = null)
    {
        var services = ReconcileTestServices.Create();
        var contexts = new ReconcileDbContextFactory(Options.Create(new ClusterOptions { ReconcileTimeout = TimeSpan.FromSeconds(30) }), services);
        return new AppliedSnapshotReconciler(contexts, loaders, issues, NullLogger<AppliedSnapshotReconciler>.Instance, new AppliedSnapshotBudget(Budget), world.Time, signal);
    }

    private static async Task<ReconcileResult> ReconcileOnceAsync(ReeveDbContext source, AppliedSnapshotReconciler reconciler, CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(source.Database.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var context = new ReconcileContext(AppliedSnapshotReconciler.Type, 0, 1, 1, true, null, null, transaction, _ => throw new NotSupportedException());
        return await reconciler.ReconcileAsync(context, cancellationToken);
    }

    private static Task PublishAsync(AppliedSnapshotReconciler reconciler, ReconcileResult result) => PublishAsync(result);
}
