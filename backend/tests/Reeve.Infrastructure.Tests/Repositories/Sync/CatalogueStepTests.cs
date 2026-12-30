using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Repositories.Sync;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories.Sync;

public sealed class CatalogueStepTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private readonly string databaseName = Guid.NewGuid().ToString();
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 7, 1, 8, 0, 0, TimeSpan.Zero));
    private readonly RecordedSyncs syncs;
    private CatalogueMemory memory = new();
    private IFeatureConfig<IndexesConfig>? managed;

    public CatalogueStepTests() => syncs = new RecordedSyncs(NewDb, time);

    [Fact]
    public async Task A_repository_that_was_never_synced_is_synced_and_then_again_six_hours_after_the_success()
    {
        var plugin = await AddPluginAsync("acme/new");

        (await RunAsync()).Should().Be("1 repository synced");
        syncs.Take().Should().Equal(plugin);

        time.Advance(TimeSpan.FromHours(6) - Minute);
        (await RunAsync()).Should().BeNull("nothing is due");
        syncs.Take().Should().BeEmpty();

        time.Advance(Minute);
        await RunAsync();
        syncs.Take().Should().Equal(plugin);
    }

    [Fact]
    public async Task The_next_run_is_due_with_the_first_repository_that_is_due()
    {
        (await NextInAsync()).Should().BeNull("nothing is there to sync");

        await AddPluginAsync("acme/steady");
        (await NextInAsync()).Should().Be(TimeSpan.FromHours(6));

        time.Advance(TimeSpan.FromHours(1));
        syncs.Fail(await AddPluginAsync("acme/offline"));
        (await NextInAsync()).Should().Be(TimeSpan.FromMinutes(5));

        time.Advance(TimeSpan.FromMinutes(5));
        (await NextInAsync()).Should().Be(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task A_sync_that_failed_by_hand_is_retried_after_the_first_delay()
    {
        var plugin = await AddPluginAsync("acme/flaky");
        await RunAsync();
        time.Advance(TimeSpan.FromHours(1));
        syncs.Fail(plugin);
        await syncs.SyncAsync(plugin.Kind, plugin.RepositoryId, null, RepositorySyncTrigger.Requested, CancellationToken.None);

        (await NextInAsync()).Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Every_kind_is_synced_and_a_disabled_repository_is_not()
    {
        var index = await AddIndexAsync("acme");
        var plugin = await AddPluginAsync("acme/plugin");
        var blueprint = await AddBlueprintAsync();
        var widget = await AddWidgetAsync();
        await AddPluginAsync("acme/disabled", enabled: false);

        (await RunAsync()).Should().Be("4 repositories synced");

        syncs.Take().Should().Equal(index, plugin, blueprint, widget);
        (await RunAsync()).Should().BeNull();
    }

    [Fact]
    public async Task A_failing_repository_is_retried_after_five_ten_and_twenty_minutes_and_at_most_every_six_hours()
    {
        var plugin = await AddPluginAsync("acme/offline");
        syncs.Fail(plugin);
        await RunAsync();
        syncs.Take();

        foreach (var minutes in new[] { 5, 10, 20, 40, 80, 160, 320, 360, 360 })
        {
            time.Advance(TimeSpan.FromMinutes(minutes) - Minute);
            await RunAsync();
            syncs.Take().Should().BeEmpty($"the retry waits {minutes} minutes");
            time.Advance(Minute);
            (await RunAsync()).Should().Be("1 of 1 repository failed");
            syncs.Take().Should().Equal(plugin);
        }
    }

    [Fact]
    public async Task A_success_in_between_starts_the_retries_from_five_minutes_again()
    {
        var plugin = await AddPluginAsync("acme/flaky");
        syncs.Fail(plugin);
        await RunAsync();
        time.Advance(TimeSpan.FromMinutes(5));
        await RunAsync();
        time.Advance(Minute);
        syncs.Heal(plugin);
        await syncs.SyncAsync(plugin.Kind, plugin.RepositoryId, null, RepositorySyncTrigger.Requested, CancellationToken.None);
        syncs.Take();
        syncs.Fail(plugin);

        time.Advance(TimeSpan.FromHours(6));
        await RunAsync();
        syncs.Take().Should().Equal(plugin);
        time.Advance(TimeSpan.FromMinutes(5));
        await RunAsync();
        syncs.Take().Should().Equal(plugin);
    }

    [Fact]
    public async Task After_a_restart_a_failed_repository_starts_at_the_first_delay_again()
    {
        var plugin = await AddPluginAsync("acme/offline");
        syncs.Fail(plugin);
        await RunAsync();
        time.Advance(TimeSpan.FromMinutes(5));
        await RunAsync();
        syncs.Take();

        memory = new CatalogueMemory();
        time.Advance(TimeSpan.FromMinutes(5));
        await RunAsync();

        syncs.Take().Should().Equal(plugin);
    }

    [Fact]
    public async Task A_sync_that_throws_is_counted_waits_for_its_retry_and_does_not_stop_the_others()
    {
        var slow = await AddPluginAsync("acme/slow");
        var healthy = await AddPluginAsync("acme/healthy");
        syncs.Throw(slow, new TimeoutException("no answer"));

        (await RunAsync()).Should().Be("1 of 2 repositories failed");
        syncs.Take().Should().BeEquivalentTo([slow, healthy]);

        time.Advance(Minute);
        await RunAsync();
        syncs.Take().Should().BeEmpty("the row holds no trace of the attempt, and it still waits five minutes");
        time.Advance(TimeSpan.FromMinutes(4));
        await RunAsync();
        syncs.Take().Should().Equal(slow);
    }

    [Fact]
    public async Task A_sync_that_ends_with_an_error_on_the_row_counts_as_failed()
    {
        var plugin = await AddPluginAsync("acme/refused");
        syncs.EndWithRowError(plugin);

        (await RunAsync()).Should().Be("1 of 1 repository failed");
        time.Advance(TimeSpan.FromMinutes(5));
        await RunAsync();
        syncs.Take();

        time.Advance(TimeSpan.FromMinutes(5));
        await RunAsync();
        syncs.Take().Should().BeEmpty("the second failure in a row waits ten minutes");
    }

    [Fact]
    public async Task A_repository_removed_before_its_sync_is_neither_synced_nor_failed()
    {
        var plugin = await AddPluginAsync("acme/removed");
        syncs.Answer(plugin, new RepositorySyncResult.NotFound());

        (await RunAsync()).Should().BeNull();
    }

    [Fact]
    public async Task The_repositories_of_an_index_are_not_synced_a_second_time_in_the_run_that_synced_the_index()
    {
        var index = await AddIndexAsync("acme");
        var child = await AddPluginAsync("acme/child", index.RepositoryId);
        syncs.Cascade(index, child);

        await RunAsync();
        syncs.Take().Should().Equal(index, child);

        time.Advance(Minute);
        await RunAsync();
        syncs.Take().Should().BeEmpty();
    }

    [Fact]
    public async Task A_repository_the_index_did_not_sync_follows_in_the_next_run()
    {
        var index = await AddIndexAsync("acme");
        var child = await AddPluginAsync("acme/child", index.RepositoryId);

        await RunAsync();
        syncs.Take().Should().Equal(index);

        time.Advance(Minute);
        await RunAsync();
        syncs.Take().Should().Equal(child);
    }

    [Fact]
    public async Task The_repositories_of_an_index_that_failed_are_synced_in_the_same_run()
    {
        var index = await AddIndexAsync("acme");
        var child = await AddPluginAsync("acme/child", index.RepositoryId);
        syncs.Fail(index);

        (await RunAsync()).Should().Be("1 of 2 repositories failed");

        syncs.Take().Should().Equal(index, child);
    }

    [Fact]
    public async Task Declared_indexes_get_their_rows_first_and_a_changed_list_is_synced_at_the_next_run()
    {
        var acme = DeclaredIndexes.Index("acme");
        var globex = DeclaredIndexes.Index("globex") with { Priority = 5 };
        managed = new DeclaredIndexes(acme);
        await RunAsync();
        syncs.Take().Should().Equal(Target(acme));
        await using (var db = NewDb())
            (await db.ResourceIndexes.SingleAsync()).Id.Should().Be(acme.Id);

        time.Advance(Minute);
        managed = new DeclaredIndexes(DeclaredIndexes.Index("acme"));
        await RunAsync();
        syncs.Take().Should().BeEmpty("the reloaded list is the same");

        time.Advance(Minute);
        managed = new DeclaredIndexes(acme, globex);
        await RunAsync();
        syncs.Take().Should().Equal(Target(globex), Target(acme));
    }

    [Fact]
    public async Task A_changed_token_makes_the_declared_indexes_due_and_the_same_token_does_not()
    {
        managed = new DeclaredIndexes(DeclaredIndexes.Index("acme", "first-token"));
        await RunAsync();
        syncs.Take();

        managed = new DeclaredIndexes(DeclaredIndexes.Index("acme", "first-token"));
        await RunAsync();
        syncs.Take().Should().BeEmpty();

        managed = new DeclaredIndexes(DeclaredIndexes.Index("acme", "second-token"));
        await RunAsync();
        syncs.Take().Should().ContainSingle();
    }

    [Fact]
    public async Task A_change_whose_run_was_stopped_is_synced_by_the_next_run()
    {
        var acme = DeclaredIndexes.Index("acme");
        var globex = DeclaredIndexes.Index("globex");
        managed = new DeclaredIndexes(acme, globex);
        await RunAsync();
        syncs.Take();
        managed = new DeclaredIndexes(acme with { Branch = "next" }, globex);
        using var stop = new CancellationTokenSource();
        syncs.StopDuring(Target(acme), stop);

        await this.Invoking(test => test.RunAsync(stop.Token)).Should().ThrowAsync<OperationCanceledException>();
        syncs.Take().Should().Equal(Target(acme));

        await RunAsync();
        syncs.Take().Should().Equal(Target(acme), Target(globex));
    }

    private static RepositorySyncTarget Target(IndexConfig index) => new(RepositorySyncKind.Index, index.Id);

    private async Task<string?> RunAsync(CancellationToken stop = default) => (await RunStepAsync(stop)).Detail;

    private async Task<TimeSpan?> NextInAsync() => (await RunStepAsync()).NextIn;

    private async Task<StepOutcome.Done> RunStepAsync(CancellationToken stop = default)
    {
        await using var db = NewDb();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => time.GetUtcNow());
        var indexes = managed ?? new IndexesConfigFromRows(db);
        var materialization = new ResourceIndexMaterializationService(
            db, new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions())), clock, Substitute.For<IActivePluginUpdates>(),
            NullLogger<ResourceIndexMaterializationService>.Instance, TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend()));
        var systemUser = Substitute.For<IPluginSystemUserResolver>();
        systemUser.GetSystemUserIdAsync(default).ReturnsForAnyArgs(Guid.NewGuid());
        var step = new CatalogueStep(
            db, indexes, new ManagedIndexRows(db, indexes, materialization, clock), systemUser, syncs, memory, time,
            NullLogger<CatalogueStep>.Instance);

        return (await step.RunAsync(stop)).Should().BeOfType<StepOutcome.Done>().Subject;
    }

    private ReeveDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(databaseName).Options);

    private async Task<RepositorySyncTarget> AddAsync(RepositorySyncKind kind, Guid id, object row)
    {
        await using var db = NewDb();
        db.Add(row);
        await db.SaveChangesAsync();
        return new RepositorySyncTarget(kind, id);
    }

    private Task<RepositorySyncTarget> AddIndexAsync(string name)
    {
        var id = Guid.NewGuid();
        return AddAsync(RepositorySyncKind.Index, id, new ResourceIndex(
            id, name, $"https://github.com/{name}/index.json", "main", 0, null, Guid.NewGuid(), time.GetUtcNow()));
    }

    private Task<RepositorySyncTarget> AddPluginAsync(string slug, Guid? ownerIndexId = null, bool enabled = true)
    {
        var id = Guid.NewGuid();
        return AddAsync(RepositorySyncKind.Plugin, id, new PluginRepository(
            id, slug, slug, null, enabled, PluginRepositoryProvider.GitHub, Guid.NewGuid(), time.GetUtcNow(), null, ownerIndexId));
    }

    private Task<RepositorySyncTarget> AddBlueprintAsync()
    {
        var id = Guid.NewGuid();
        return AddAsync(RepositorySyncKind.Blueprint, id, new BlueprintRepository(
            id, "Blueprints", "https://github.com/acme/blueprints", "main", "/", null, true, BlueprintTrustLevel.Community, Guid.NewGuid(), time.GetUtcNow()));
    }

    private Task<RepositorySyncTarget> AddWidgetAsync()
    {
        var id = Guid.NewGuid();
        return AddAsync(RepositorySyncKind.Widget, id, new WidgetRepository(
            id, "Widgets", "https://github.com/acme/widgets", "main", "/", null, true, WidgetTrustLevel.Community, Guid.NewGuid(), time.GetUtcNow()));
    }

    private sealed class RecordedSyncs(Func<ReeveDbContext> newDb, TimeProvider time) : IRepositorySyncs
    {
        private readonly List<RepositorySyncTarget> calls = [];
        private readonly Dictionary<RepositorySyncTarget, Func<Task<RepositorySyncResult>>> answers = [];

        public Task StartDueAsync() => Task.CompletedTask;

        public IReadOnlyList<RepositorySyncTarget> Take()
        {
            var taken = calls.ToList();
            calls.Clear();
            return taken;
        }

        public void Heal(RepositorySyncTarget target) => answers.Remove(target);

        public void Answer(RepositorySyncTarget target, RepositorySyncResult result) => answers[target] = () => Task.FromResult(result);

        public void Throw(RepositorySyncTarget target, Exception failure) =>
            answers[target] = () => Task.FromException<RepositorySyncResult>(failure);

        public void Fail(RepositorySyncTarget target) => answers[target] = async () =>
        {
            await RecordAsync(target, "offline");
            return new RepositorySyncResult.Failed("offline");
        };

        public void EndWithRowError(RepositorySyncTarget target) => answers[target] = async () =>
        {
            await RecordAsync(target, "a release is refused");
            return new RepositorySyncResult.Synced();
        };

        public void Cascade(RepositorySyncTarget index, RepositorySyncTarget child) => answers[index] = async () =>
        {
            await RecordAsync(index, null);
            return await SyncAsync(child.Kind, child.RepositoryId, null, RepositorySyncTrigger.Requested, CancellationToken.None);
        };

        public void StopDuring(RepositorySyncTarget target, CancellationTokenSource stop) => answers[target] = async () =>
        {
            answers.Remove(target);
            await stop.CancelAsync();
            throw new OperationCanceledException(stop.Token);
        };

        public async Task<RepositorySyncResult> SyncAsync(
            RepositorySyncKind kind, Guid repositoryId, Guid? actorUserId, RepositorySyncTrigger trigger, CancellationToken cancellationToken)
        {
            var target = new RepositorySyncTarget(kind, repositoryId);
            calls.Add(target);
            if (answers.TryGetValue(target, out var answer)) return await answer();

            await RecordAsync(target, null);
            return new RepositorySyncResult.Synced();
        }

        private async Task RecordAsync(RepositorySyncTarget target, string? error)
        {
            await using var db = newDb();
            var entry = db.Entry(await FindAsync(db, target));
            var stamp = target.Kind is RepositorySyncKind.Plugin or RepositorySyncKind.Index
                ? nameof(PluginRepository.LastSyncedAtUtc)
                : nameof(BlueprintRepository.LastFetchedUtc);
            entry.Property(stamp).CurrentValue = time.GetUtcNow();
            entry.Property(nameof(PluginRepository.LastSyncError)).CurrentValue = error;
            await db.SaveChangesAsync();
        }

        private static async Task<object> FindAsync(ReeveDbContext db, RepositorySyncTarget target) => target.Kind switch
        {
            RepositorySyncKind.Plugin => await db.PluginRepositories.SingleAsync(r => r.Id == target.RepositoryId),
            RepositorySyncKind.Blueprint => await db.BlueprintRepositories.SingleAsync(r => r.Id == target.RepositoryId),
            RepositorySyncKind.Widget => await db.WidgetRepositories.SingleAsync(r => r.Id == target.RepositoryId),
            _ => await db.ResourceIndexes.SingleAsync(r => r.Id == target.RepositoryId),
        };
    }
}
