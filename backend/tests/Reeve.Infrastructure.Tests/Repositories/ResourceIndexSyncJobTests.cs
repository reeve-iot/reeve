using System.Net;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Configuration;
using Reeve.Application.Repositories;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Repositories.Sync;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class ResourceIndexSyncJobTests : IDisposable
{
    private sealed class FixedClock : ISystemClock { public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch; }

    private sealed class CountingHandler : HttpMessageHandler
    {
        private int requests;

        public int Requests => Volatile.Read(ref requests);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{ "schemaVersion": 1, "entries": [] }"""),
            });
        }
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        private int healthy;

        public int Healthy => Volatile.Read(ref healthy);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.Contains("/hung/", StringComparison.Ordinal))
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            Interlocked.Increment(ref healthy);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{ "schemaVersion": 1, "entries": [] }"""),
            };
        }
    }

    private sealed class RecordingLogger : ILogger<ResourceIndexSyncJob>
    {
        private readonly object gate = new();
        private readonly List<(LogLevel Level, string Message)> entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (gate) return entries.ToList();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (gate) entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private static readonly Guid Creator = Guid.NewGuid();

    private readonly CountingTime time = new();
    private readonly ManagedIndexesSignal signal = new();
    private readonly CountingHandler handler = new();
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);

    public ResourceIndexSyncJobTests()
    {
        creatorResolver.GetSystemUserIdAsync(default).ReturnsForAnyArgs(Creator);
    }

    public void Dispose() => db.Dispose();

    private readonly IPluginSystemUserResolver creatorResolver = Substitute.For<IPluginSystemUserResolver>();
    private readonly RecordingLogger logger = new();

    private ResourceIndexSyncJob Job(bool safeMode = false, HttpClient? client = null, int? intervalHours = null, IFeatureConfig<IndexesConfig>? config = null)
    {
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions()));
        var clock = new FixedClock();
        var materialization = new ResourceIndexMaterializationService(
            db, hostPolicy, clock, Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(), NullLogger<ResourceIndexMaterializationService>.Instance, Reeve.Infrastructure.Tests.ObjectStorage.TestObjectStorageHelpers.CreateProvider(new Reeve.Infrastructure.Tests.ObjectStorage.InMemoryObjectStorageBackend()));
        var sync = new ResourceIndexSyncService(
            db, new SingleClientFactory(client ?? new HttpClient(handler)), Substitute.For<IRepositoryCredentialStore>(), hostPolicy,
            materialization,
            Substitute.For<Reeve.Application.Plugins.IPluginRepositoryService>(),
            Substitute.For<Reeve.Application.Blueprints.IBlueprintRepositoryService>(),
            Substitute.For<Reeve.Application.Widgets.IWidgetRepositoryService>(),
            clock, NullLogger<ResourceIndexSyncService>.Instance);
        var indexes = config ?? new IndexesConfigFromRows(db);
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(ReeveDbContext)).Returns(db);
        provider.GetService(typeof(IRepositorySyncs)).Returns(new DirectRepositorySyncs(() => sync));
        provider.GetService(typeof(IPluginSystemUserResolver)).Returns(creatorResolver);
        provider.GetService(typeof(ManagedIndexRows)).Returns(new ManagedIndexRows(db, indexes, materialization, clock));
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(scope);
        var safe = Substitute.For<ISafeModeState>();
        safe.IsActive.Returns(safeMode);
        var resourceOptions = intervalHours is { } hours ? new ResourceIndexOptions { IndexSyncIntervalHours = hours } : new ResourceIndexOptions();
        return new ResourceIndexSyncJob(
            factory, Options.Create(resourceOptions), safe, indexes, signal,
            new Reeve.Infrastructure.Tests.Helpers.InlineConfigActionRunner(), time, logger);
    }

    private async Task SeedEnabledIndexAsync()
    {
        db.ResourceIndexes.Add(new ResourceIndex(Guid.NewGuid(), "Acme", "https://github.com/acme/index/raw/master/index.json",
            "master", priority: 0, credentialId: null, createdByUserId: Guid.NewGuid(), createdAtUtc: DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task While_owned_the_first_fetch_is_staggered_then_repeats_each_interval_and_stops_with_the_tenure()
    {
        await SeedEnabledIndexAsync();
        var run = new OwnedJobRun<ResourceIndexSyncJob>(Job(), time, ResourceIndexSyncJob.Key);
        await CountingTime.UntilAsync(() => time.Timers >= 1, "the stagger is registered");
        handler.Requests.Should().Be(0, "the first fetch waits out the stagger");

        time.Advance(ResourceIndexSyncJob.FirstRunDelay);
        await CountingTime.UntilAsync(() => handler.Requests == 1, "the first fetch ran");
        await CountingTime.UntilAsync(() => time.Timers >= 2, "the interval wait is registered");
        time.Advance(TimeSpan.FromHours(6));
        await CountingTime.UntilAsync(() => handler.Requests == 2, "the next interval fetched again");

        await run.LoseAsync();
        time.Advance(TimeSpan.FromHours(24));

        handler.Requests.Should().Be(2, "no fetch starts once the tenure ended");
    }

    [Fact]
    public async Task A_change_of_the_declared_indexes_runs_the_next_pass_without_waiting_out_the_interval()
    {
        await SeedEnabledIndexAsync();
        var run = new OwnedJobRun<ResourceIndexSyncJob>(Job(), time, ResourceIndexSyncJob.Key);
        await CountingTime.UntilAsync(() => time.Timers >= 1, "the stagger is registered");
        time.Advance(ResourceIndexSyncJob.FirstRunDelay);
        await CountingTime.UntilAsync(() => handler.Requests == 1, "the first fetch ran");
        await CountingTime.UntilAsync(() => time.Timers >= 2, "the interval wait is registered");

        signal.Raise();

        await CountingTime.UntilAsync(() => handler.Requests == 2, "the change ran a pass before the interval ended");
        await run.LoseAsync();
    }

    [Fact]
    public async Task A_refused_tenure_check_fetches_no_index()
    {
        await SeedEnabledIndexAsync();
        var context = new TestOwnedContext(ResourceIndexSyncJob.Key);
        context.Revoke();

        var pass = () => Job().SyncAllAsync(context, CancellationToken.None);

        await pass.Should().ThrowAsync<OwnershipLostException>();
        handler.Requests.Should().Be(0);
    }

    [Fact]
    public async Task In_safe_mode_the_job_stays_idle_and_fetches_nothing()
    {
        await SeedEnabledIndexAsync();

        await Job(safeMode: true).RunAsync(new TestOwnedContext(ResourceIndexSyncJob.Key), CancellationToken.None);

        handler.Requests.Should().Be(0);
    }

    [Fact]
    public async Task An_index_whose_host_times_out_is_a_failure_of_that_index_and_the_others_are_still_fetched()
    {
        var hungId = Guid.NewGuid();
        db.ResourceIndexes.Add(new ResourceIndex(hungId, "Hung", "https://github.com/hung/index/raw/master/index.json",
            "master", priority: 1, credentialId: null, createdByUserId: Guid.NewGuid(), createdAtUtc: DateTimeOffset.UnixEpoch));
        db.ResourceIndexes.Add(new ResourceIndex(Guid.NewGuid(), "Acme", "https://github.com/acme/index/raw/master/index.json",
            "master", priority: 0, credentialId: null, createdByUserId: Guid.NewGuid(), createdAtUtc: DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        var hanging = new HangingHandler();
        var job = Job(client: new HttpClient(hanging) { Timeout = TimeSpan.FromMilliseconds(300) });

        var pass = () => job.SyncAllAsync(new TestOwnedContext(ResourceIndexSyncJob.Key), CancellationToken.None);

        await pass.Should().NotThrowAsync("a timeout is a per-index failure, not the tenure ending");
        hanging.Healthy.Should().Be(1, "the healthy index is fetched although the hung one timed out");
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Which.Message.Should().Contain(hungId.ToString());
    }

    private async Task<(Task Run, CancellationTokenSource Stop)> StartAsync(ResourceIndexSyncJob job, TestOwnedContext? context = null)
    {
        var stop = new CancellationTokenSource();
        var run = Task.Run(() => job.RunAsync(context ?? new TestOwnedContext(ResourceIndexSyncJob.Key), stop.Token));
        await CountingTime.UntilAsync(() => time.Timers >= 1, "the stagger is registered");
        time.Advance(ResourceIndexSyncJob.FirstRunDelay);
        return (run, stop);
    }

    private static async Task EndAsync(Task run, CancellationTokenSource stop)
    {
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        stop.Dispose();
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(0, 6)]
    [InlineData(-3, 6)]
    public async Task The_next_pass_comes_after_the_configured_hours_and_a_non_positive_setting_means_six(int configured, int effective)
    {
        await SeedEnabledIndexAsync();
        var (run, stop) = await StartAsync(Job(intervalHours: configured));
        await CountingTime.UntilAsync(() => handler.Requests == 1, "the first fetch ran");
        await CountingTime.UntilAsync(() => time.Timers >= 2, "the interval wait is registered");

        var firedBefore = time.Fired;
        time.Advance(TimeSpan.FromHours(effective) - TimeSpan.FromMinutes(1));
        time.Fired.Should().Be(firedBefore, "the interval has not passed yet");
        time.Advance(TimeSpan.FromMinutes(1));

        await CountingTime.UntilAsync(() => handler.Requests == 2, "the interval passed");
        await EndAsync(run, stop);
    }

    [Fact]
    public async Task A_pass_woken_by_a_change_leaves_no_interval_wait_behind()
    {
        await SeedEnabledIndexAsync();
        var (run, stop) = await StartAsync(Job());
        await CountingTime.UntilAsync(() => handler.Requests == 1, "the first fetch ran");
        await CountingTime.UntilAsync(() => time.Timers >= 2, "the interval wait is registered");
        signal.Raise();
        await CountingTime.UntilAsync(() => handler.Requests == 2, "the change ran a pass");
        await CountingTime.UntilAsync(() => time.Timers >= 3, "the next interval wait is registered");
        var firedBefore = time.Fired;

        time.Advance(TimeSpan.FromHours(6));

        await CountingTime.UntilAsync(() => handler.Requests == 3, "the interval passed");
        (time.Fired - firedBefore).Should().Be(1, "the wait the change cut short was cancelled and cannot fire");
        await EndAsync(run, stop);
    }

    [Fact]
    public async Task A_pass_that_fails_is_logged_and_the_job_goes_on_with_the_next_pass()
    {
        creatorResolver.GetSystemUserIdAsync(default).ReturnsForAnyArgs(_ => throw new InvalidOperationException("no system user"), _ => Task.FromResult(Creator));
        var declared = DeclaredIndexes.Index("acme");
        var (run, stop) = await StartAsync(Job(config: new DeclaredIndexes(declared)));
        await CountingTime.UntilAsync(() => time.Timers >= 2, "the interval wait is registered after the failed pass");
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Error);
        handler.Requests.Should().Be(0);

        time.Advance(TimeSpan.FromHours(6));

        await CountingTime.UntilAsync(() => handler.Requests == 1, "the next pass ran");
        run.IsCompleted.Should().BeFalse();
        await EndAsync(run, stop);
    }

    [Fact]
    public async Task A_job_that_lost_its_tenure_ends_instead_of_going_on_with_the_next_pass()
    {
        await SeedEnabledIndexAsync();
        var context = new TestOwnedContext(ResourceIndexSyncJob.Key);
        context.Revoke();

        var (run, stop) = await StartAsync(Job(), context);

        await CountingTime.UntilAsync(() => run.IsCompleted, "the job ended");
        await run.Invoking(task => task).Should().ThrowAsync<OwnershipLostException>();
        handler.Requests.Should().Be(0);
        stop.Dispose();
    }

    [Fact]
    public async Task Declared_indexes_get_their_rows_before_the_first_fetch_and_are_then_fetched()
    {
        var declared = DeclaredIndexes.Index("acme");

        await Job(config: new DeclaredIndexes(declared)).SyncAllAsync(new TestOwnedContext(ResourceIndexSyncJob.Key), CancellationToken.None);

        (await db.ResourceIndexes.AsNoTracking().SingleAsync()).Id.Should().Be(declared.Id);
        handler.Requests.Should().Be(1);
    }

    [Fact]
    public async Task A_refused_tenure_check_creates_no_declared_row()
    {
        var context = new TestOwnedContext(ResourceIndexSyncJob.Key);
        context.Revoke();

        var pass = () => Job(config: new DeclaredIndexes(DeclaredIndexes.Index("acme"))).SyncAllAsync(context, CancellationToken.None);

        await pass.Should().ThrowAsync<OwnershipLostException>();
        (await db.ResourceIndexes.AsNoTracking().CountAsync()).Should().Be(0);
    }

    private sealed class EntryHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    { "schemaVersion": 1, "entries": [
                      { "type": "blueprint", "id": "night-light", "source": "raw", "repo": "acme/blueprints", "ref": "main", "version": "1.0.0" } ] }
                    """),
            });
    }

    private sealed class RefuseEntriesOfIndex(Guid indexId, string? sqlState) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<ResourceIndexEntry>()
                .Any(e => e.State == EntityState.Added && e.Entity.IndexId == indexId))
                throw new DbUpdateException("save", sqlState is null ? null : new Npgsql.PostgresException("refused", "ERROR", "ERROR", sqlState));
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Theory]
    [InlineData("23505", true)]
    [InlineData("22001", true)]
    [InlineData("40001", false)]
    [InlineData(null, false)]
    public async Task An_index_whose_entries_cannot_be_saved_records_a_refused_row_and_the_next_index_still_syncs(string? sqlState, bool recorded)
    {
        var databaseName = Guid.NewGuid().ToString();
        var badId = Guid.NewGuid();
        var goodId = Guid.NewGuid();
        var interceptor = new RefuseEntriesOfIndex(badId, sqlState);
        ReeveDbContext NewContext() => new(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(interceptor)
            .Options);
        await using (var seed = NewContext())
        {
            seed.ResourceIndexes.Add(new ResourceIndex(badId, "Bad", "https://github.com/bad/index/raw/master/index.json",
                "master", priority: 1, credentialId: null, createdByUserId: Guid.NewGuid(), createdAtUtc: DateTimeOffset.UnixEpoch));
            seed.ResourceIndexes.Add(new ResourceIndex(goodId, "Good", "https://github.com/good/index/raw/master/index.json",
                "master", priority: 0, credentialId: null, createdByUserId: Guid.NewGuid(), createdAtUtc: DateTimeOffset.UnixEpoch));
            await seed.SaveChangesAsync();
        }
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions()));
        var clock = new FixedClock();
        var contexts = new List<ReeveDbContext>();
        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(_ =>
        {
            var context = NewContext();
            contexts.Add(context);
            var materialization = new ResourceIndexMaterializationService(
                context, hostPolicy, clock, Substitute.For<IActivePluginUpdates>(), NullLogger<ResourceIndexMaterializationService>.Instance,
                Reeve.Infrastructure.Tests.ObjectStorage.TestObjectStorageHelpers.CreateProvider(new Reeve.Infrastructure.Tests.ObjectStorage.InMemoryObjectStorageBackend()));
            var sync = new ResourceIndexSyncService(
                context, new SingleClientFactory(new HttpClient(new EntryHandler())), Substitute.For<IRepositoryCredentialStore>(), hostPolicy,
                materialization,
                Substitute.For<Reeve.Application.Plugins.IPluginRepositoryService>(),
                Substitute.For<Reeve.Application.Blueprints.IBlueprintRepositoryService>(),
                Substitute.For<Reeve.Application.Widgets.IWidgetRepositoryService>(),
                clock, NullLogger<ResourceIndexSyncService>.Instance);
            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(IRepositorySyncs)).Returns(new DirectRepositorySyncs(() => sync));
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            return scope;
        });
        await using var reader = NewContext();
        var job = new ResourceIndexSyncJob(
            factory, Options.Create(new ResourceIndexOptions()), Substitute.For<ISafeModeState>(), new IndexesConfigFromRows(reader), signal,
            new Reeve.Infrastructure.Tests.Helpers.InlineConfigActionRunner(), time, logger);

        await job.SyncAllAsync(new TestOwnedContext(ResourceIndexSyncJob.Key), CancellationToken.None);

        var bad = await reader.ResourceIndexes.AsNoTracking().SingleAsync(i => i.Id == badId);
        if (recorded)
            bad.LastSyncError.Should().NotBeNullOrEmpty("a row the database refuses is recorded on the index it belongs to");
        else
            bad.LastSyncError.Should().BeNull("contention or a connection fault is left to the next pass");
        (await reader.ResourceIndexEntries.AsNoTracking().CountAsync(e => e.IndexId == goodId))
            .Should().Be(1, "the index synced after the failed one saves its entries");
        (await reader.ResourceIndexes.AsNoTracking().SingleAsync(i => i.Id == goodId)).LastSyncError.Should().BeNull();
        foreach (var context in contexts) await context.DisposeAsync();
    }

    [Fact]
    public async Task In_safe_mode_the_job_says_it_is_idle()
    {
        await Job(safeMode: true).RunAsync(new TestOwnedContext(ResourceIndexSyncJob.Key), CancellationToken.None);

        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Information);
    }
}
