using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Plugins.Testing;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginArtifactRetentionAfterUpdateTests
{
    private const string TypeId = "acme.light";
    private static readonly DateTimeOffset Now = new(2026, 10, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LongSettled = Now.AddDays(-30);

    private static string Digest(char c) => new(c, 64);

    private static string Manifest(string typeId) => $$"""{"pluginTypeId":"{{typeId}}"}""";

    private sealed class Harness
    {
        public required string DatabaseName { get; init; }
        public required ReeveDbContext Db { get; init; }
        public required Guid RepositoryId { get; init; }
        public TestPluginArtifactStore Store { get; } = new();
        public IActivePluginUpdates Updates { get; } = Substitute.For<IActivePluginUpdates>();
        public bool GrantLock { get; set; } = true;
        public bool LockLost { get; set; }
        public List<string> LockKeys { get; } = [];
        public Func<Task>? OnAcquire { get; set; }
        public HashSet<string> Denied { get; } = [];
        public Dictionary<string, int> DeniedTimes { get; } = [];
        public int WaitSeconds { get; set; }
        public List<int> LockCountsAtScan { get; } = [];
        public List<(LogLevel Level, string Message)> Log { get; } = [];

        public PluginArtifactRetention Retention()
        {
            var services = new ServiceCollection();
            services.AddDbContext<ReeveDbContext>(o => o
                .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(DatabaseName))
                .UseTimescaleDb());
            services.AddScoped<IPluginArtifactStore>(_ => new ScanSpy(this));
            services.AddScoped(_ => Updates);
            return new PluginArtifactRetention(
                services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                new Locks(this),
                Options.Create(new PluginsOptions { RetentionLockWaitSeconds = WaitSeconds }), new Recorder(this));
        }

        private sealed class Recorder(Harness harness) : ILogger<PluginArtifactRetention>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                harness.Log.Add((logLevel, formatter(state, exception)));
        }

        private sealed class ScanSpy(Harness harness) : IPluginArtifactStore
        {
            public long MaxArtifactBytes => harness.Store.MaxArtifactBytes;

            public Task PutAsync(string digest, byte[] content, CancellationToken cancellationToken = default) =>
                harness.Store.PutAsync(digest, content, cancellationToken);

            public Task<byte[]?> GetAsync(string digest, CancellationToken cancellationToken = default) =>
                harness.Store.GetAsync(digest, cancellationToken);

            public Task<DateTimeOffset?> GetLastWrittenUtcAsync(string digest, CancellationToken cancellationToken = default)
            {
                harness.LockCountsAtScan.Add(harness.LockKeys.Count);
                return harness.Store.GetLastWrittenUtcAsync(digest, cancellationToken);
            }

            public Task<bool> DeleteAsync(string digest, CancellationToken cancellationToken = default) =>
                harness.Store.DeleteAsync(digest, cancellationToken);
        }

        public async Task<bool> Stored(string digest) => await Store.GetAsync(digest, default) is not null;

        public async Task Release(string version, string digest, string typeId = TypeId, DateTimeOffset? written = null, Guid? repository = null)
        {
            Db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repository ?? RepositoryId, version, Now, Manifest(typeId), "https://example.test/" + version, digest, false, Now));
            await Db.SaveChangesAsync();
            await Store.PutAsync(digest, [1, 2, 3], default);
            Store.SetLastWrittenUtc(digest, written ?? LongSettled);
        }

        public async Task Record(string version, string digest, string typeId = TypeId, Guid? repository = null)
        {
            var record = new PluginInstallation(repository ?? RepositoryId, typeId, version, Guid.NewGuid(), Now);
            record.SetArtifactSnapshot(digest, "{}");
            Db.PluginInstallations.Add(record);
            await Db.SaveChangesAsync();
        }

        private sealed class Locks(Harness harness) : IClusterMutexProvider
        {
            public async Task<IClusterMutex?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default)
            {
                harness.LockKeys.Add(lockKey);
                if (harness.GrantLock && harness.OnAcquire is { } onAcquire)
                {
                    await onAcquire();
                }

                if (harness.DeniedTimes.TryGetValue(lockKey, out var left) && left > 0)
                {
                    harness.DeniedTimes[lockKey] = left - 1;
                    return null;
                }

                return harness.GrantLock && !harness.Denied.Contains(lockKey) ? new Handle(harness.LockLost) : null;
            }

            private sealed class Handle(bool lost) : IClusterMutex
            {
                public string Key => "stub";

                public string Token => "stub";

                public CancellationToken Lost => lost ? new CancellationToken(true) : CancellationToken.None;

                public TimeSpan RemainingValidity { get; set; } = lost ? TimeSpan.Zero : TimeSpan.FromSeconds(27);

                public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
        }
    }

    private static async Task<Harness> StartAsync(string name)
    {
        var databaseName = name + "_" + Guid.NewGuid().ToString("N")[..8];
        var db = await TestDbContextFactory.CreateAsync(databaseName);
        var repositoryId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(
            repositoryId, "acme-repo", "Acme Repo", null, true, PluginRepositoryProvider.GitHub, Guid.NewGuid(), Now));
        await db.SaveChangesAsync();
        return new Harness { DatabaseName = databaseName, Db = db, RepositoryId = repositoryId };
    }

    private static async Task<Harness> OwnersExampleAsync(string name)
    {
        var h = await StartAsync(name);
        await h.Release("1.0.0", Digest('a'));
        await h.Release("1.1.0", Digest('b'));
        await h.Release("1.2.0", Digest('c'));
        await h.Release("1.3.0", Digest('d'));
        await h.Record("1.3.0", Digest('d'));
        return h;
    }

    [Fact]
    public async Task Owners_example_keeps_three_stored_artifacts_and_deletes_the_oldest()
    {
        var h = await OwnersExampleAsync(nameof(Owners_example_keeps_three_stored_artifacts_and_deletes_the_oldest));

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        (await h.Stored(Digest('a'))).Should().BeFalse();
        (await h.Stored(Digest('b'))).Should().BeTrue();
        (await h.Stored(Digest('c'))).Should().BeTrue();
        (await h.Stored(Digest('d'))).Should().BeTrue();
        h.LockKeys.Should().Equal(
            PluginRepositoryService.InstallLockKey(h.RepositoryId, TypeId), PluginRepositoryService.UpdateStartLockKey(TypeId));
    }

    [Fact]
    public async Task The_scan_of_the_store_runs_before_any_lock_is_asked_for()
    {
        var h = await OwnersExampleAsync(nameof(The_scan_of_the_store_runs_before_any_lock_is_asked_for));

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        h.LockCountsAtScan.Should().NotBeEmpty().And.OnlyContain(count => count == 0, "the locks are held for the decision and the deletes only");
    }

    [Fact]
    public async Task A_lock_that_is_taken_for_a_while_is_waited_for_so_the_reclaim_still_runs()
    {
        var h = await OwnersExampleAsync(nameof(A_lock_that_is_taken_for_a_while_is_waited_for_so_the_reclaim_still_runs));
        h.WaitSeconds = 10;
        h.DeniedTimes[PluginRepositoryService.InstallLockKey(h.RepositoryId, TypeId)] = 2;
        h.DeniedTimes[PluginRepositoryService.UpdateStartLockKey(TypeId)] = 1;

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        (await h.Stored(Digest('a'))).Should().BeFalse("a pass that loses a race to another pass is delayed, not dropped");
        (await h.Stored(Digest('b'))).Should().BeTrue();
    }

    [Fact]
    public async Task A_lock_lost_before_the_deletes_stops_the_pass_with_every_object_still_stored()
    {
        var h = await OwnersExampleAsync(nameof(A_lock_lost_before_the_deletes_stops_the_pass_with_every_object_still_stored));
        h.LockLost = true;

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        (await h.Stored(Digest('a'))).Should().BeTrue("the next update's pass decides again over what is still stored");
        h.Log.Should().NotContain(entry => entry.Level == LogLevel.Warning, "a drain is not a failure");
    }

    [Fact]
    public async Task A_lock_still_taken_when_the_wait_ends_is_a_warning_and_deletes_nothing()
    {
        var h = await OwnersExampleAsync(nameof(A_lock_still_taken_when_the_wait_ends_is_a_warning_and_deletes_nothing));
        h.Denied.Add(PluginRepositoryService.UpdateStartLockKey(TypeId));

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        (await h.Stored(Digest('a'))).Should().BeTrue();
        h.Log.Should().Contain(entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task This_types_own_record_moved_while_the_pass_waited_for_the_lock_deletes_nothing()
    {
        var h = await OwnersExampleAsync(nameof(This_types_own_record_moved_while_the_pass_waited_for_the_lock_deletes_nothing));
        h.OnAcquire = async () => await h.Db.PluginInstallations.ExecuteUpdateAsync(
            s => s.SetProperty(i => i.InstalledVersion, "1.4.0"));

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        (await h.Stored(Digest('a'))).Should().BeTrue("the record is read only once the locks are held");
    }

    [Fact]
    public async Task A_version_whose_object_was_never_stored_is_not_counted_among_the_kept_three()
    {
        var h = await StartAsync(nameof(A_version_whose_object_was_never_stored_is_not_counted_among_the_kept_three));
        await h.Release("0.9.0", Digest('a'));
        await h.Release("1.0.0", Digest('b'));
        await h.Release("1.1.0", Digest('c'));
        await h.Release("1.2.0", Digest('d'));
        await h.Store.DeleteAsync(Digest('c'));
        await h.Record("1.2.0", Digest('d'));

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.2.0", "1.1.0", default);

        (await h.Stored(Digest('b'))).Should().BeTrue("1.0.0 is the highest stored version below the replaced one");
        (await h.Stored(Digest('a'))).Should().BeFalse();
    }

    [Fact]
    public async Task A_downgrade_keeps_the_target_and_the_replaced_artifact()
    {
        var h = await StartAsync(nameof(A_downgrade_keeps_the_target_and_the_replaced_artifact));
        await h.Release("1.0.0", Digest('a'));
        await h.Release("1.1.0", Digest('b'));
        await h.Release("1.2.0", Digest('c'));
        await h.Release("1.3.0", Digest('d'));
        await h.Record("1.1.0", Digest('b'));

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.1.0", "1.3.0", default);

        (await h.Stored(Digest('b'))).Should().BeTrue();
        (await h.Stored(Digest('d'))).Should().BeTrue();
        (await h.Stored(Digest('c'))).Should().BeTrue();
        (await h.Stored(Digest('a'))).Should().BeFalse();
    }

    [Fact]
    public async Task A_first_install_replaces_nothing_and_deletes_nothing()
    {
        var h = await OwnersExampleAsync(nameof(A_first_install_replaces_nothing_and_deletes_nothing));

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", null, default);

        (await h.Stored(Digest('a'))).Should().BeTrue();
    }

    [Fact]
    public async Task Another_plugin_type_in_the_same_repository_is_untouched()
    {
        var h = await OwnersExampleAsync(nameof(Another_plugin_type_in_the_same_repository_is_untouched));
        await h.Release("0.1.0", Digest('e'), typeId: "acme.other");

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        (await h.Stored(Digest('e'))).Should().BeTrue();
    }

    [Fact]
    public async Task An_object_another_record_still_names_is_kept()
    {
        var h = await OwnersExampleAsync(nameof(An_object_another_record_still_names_is_kept));
        await h.Record("5.0.0", Digest('a'), typeId: "acme.other", repository: Guid.NewGuid());

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        (await h.Stored(Digest('a'))).Should().BeTrue("the key is the content hash, so the other plugin is served by this very object");
    }

    [Fact]
    public async Task An_install_holding_the_lock_leaves_every_object_in_place()
    {
        var h = await OwnersExampleAsync(nameof(An_install_holding_the_lock_leaves_every_object_in_place));
        h.GrantLock = false;

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        (await h.Stored(Digest('a'))).Should().BeTrue();
    }

    [Fact]
    public async Task An_update_start_holding_its_lock_leaves_every_object_in_place()
    {
        var h = await OwnersExampleAsync(nameof(An_update_start_holding_its_lock_leaves_every_object_in_place));
        h.Denied.Add(PluginRepositoryService.UpdateStartLockKey(TypeId));

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        (await h.Stored(Digest('a'))).Should().BeTrue();
    }

    [Fact]
    public async Task A_record_that_does_not_name_the_target_deletes_nothing()
    {
        var h = await StartAsync(nameof(A_record_that_does_not_name_the_target_deletes_nothing));
        await h.Release("1.0.0", Digest('a'));
        await h.Release("1.1.0", Digest('b'));
        await h.Release("1.2.0", Digest('c'));
        await h.Release("1.3.0", Digest('d'));
        await h.Record("1.2.0", Digest('c'));

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        (await h.Stored(Digest('a'))).Should().BeTrue();
    }

    [Fact]
    public async Task An_update_to_another_version_in_flight_deletes_nothing()
    {
        var h = await OwnersExampleAsync(nameof(An_update_to_another_version_in_flight_deletes_nothing));
        h.Updates.ForTypeAsync(TypeId, Arg.Any<CancellationToken>())
            .Returns(new ActivePluginUpdate(Guid.NewGuid(), "1.4.0", Now, TimeSpan.FromMinutes(5)));

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        (await h.Stored(Digest('a'))).Should().BeTrue();
    }

    [Fact]
    public async Task An_unreadable_update_state_deletes_nothing_and_does_not_throw()
    {
        var h = await OwnersExampleAsync(nameof(An_unreadable_update_state_deletes_nothing_and_does_not_throw));
        h.Updates.ForTypeAsync(TypeId, Arg.Any<CancellationToken>())
            .Returns<ActivePluginUpdate?>(_ => throw new InvalidOperationException("database unavailable"));

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        (await h.Stored(Digest('a'))).Should().BeTrue();
    }

    [Fact]
    public async Task A_missing_release_history_leaves_the_store_alone()
    {
        var h = await StartAsync(nameof(A_missing_release_history_leaves_the_store_alone));
        await h.Record("1.3.0", Digest('d'));
        await h.Store.PutAsync(Digest('a'), [1], default);
        h.Store.SetLastWrittenUtc(Digest('a'), LongSettled);

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        (await h.Stored(Digest('a'))).Should().BeTrue("no release row says this object belongs to the type");
    }

    [Fact]
    public async Task A_dropped_version_with_the_bytes_of_a_kept_one_keeps_the_object()
    {
        var h = await StartAsync(nameof(A_dropped_version_with_the_bytes_of_a_kept_one_keeps_the_object));
        await h.Release("1.0.0", Digest('b'));
        await h.Release("1.1.0", Digest('b'));
        await h.Release("1.2.0", Digest('c'));
        await h.Release("1.3.0", Digest('d'));
        await h.Record("1.3.0", Digest('d'));

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        (await h.Stored(Digest('b'))).Should().BeTrue();
    }

    [Fact]
    public async Task A_record_written_while_the_pass_waited_for_the_lock_is_honoured()
    {
        var h = await OwnersExampleAsync(nameof(A_record_written_while_the_pass_waited_for_the_lock_is_honoured));
        h.OnAcquire = () => h.Record("9.0.0", Digest('a'), typeId: "acme.other", repository: Guid.NewGuid());
        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);
        (await h.Stored(Digest('a'))).Should().BeTrue();
    }

    [Fact]
    public async Task An_object_another_repositorys_release_names_is_kept()
    {
        var h = await OwnersExampleAsync(nameof(An_object_another_repositorys_release_names_is_kept));
        var other = Guid.NewGuid();
        h.Db.PluginRepositories.Add(new PluginRepository(
            other, "other-repo", "Other Repo", null, true, PluginRepositoryProvider.GitHub, Guid.NewGuid(), Now));
        await h.Db.SaveChangesAsync();
        await h.Release("3.0.0", Digest('a'), typeId: "acme.other", repository: other);

        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);

        (await h.Stored(Digest('a'))).Should().BeTrue("an install of that release may have put these bytes and not yet recorded them");
    }

    [Fact]
    public async Task An_update_staged_while_the_pass_waited_for_the_lock_keeps_its_target_object()
    {
        var h = await OwnersExampleAsync(nameof(An_update_staged_while_the_pass_waited_for_the_lock_keeps_its_target_object));
        h.OnAcquire = () =>
        {
            h.Updates.ForTypeAsync(TypeId, Arg.Any<CancellationToken>())
                .Returns(new ActivePluginUpdate(Guid.NewGuid(), "1.0.0", Now, TimeSpan.FromMinutes(5)));
            return Task.CompletedTask;
        };
        await h.Retention().ReclaimAsync(h.RepositoryId, TypeId, "1.3.0", "1.2.0", default);
        (await h.Stored(Digest('a'))).Should().BeTrue("a downgrade to 1.0.0 was staged before the delete");
    }
}
