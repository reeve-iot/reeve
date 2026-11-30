using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

public sealed class ObjectStorageMigrationHostedServiceTests
{
    [Fact]
    public async Task Trigger_publishes_a_hint_so_the_remote_leader_wakes_immediately()
    {
        var provider = BuildProviderWithDb(out _);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var cache = new MigrationStatusCache(scopeFactory);
        var bus = Substitute.For<IClusterBus>();
        var job = BuildJob(scopeFactory, cache);
        var service = new ObjectStorageMigrationHostedService(
            scopeFactory, cache, job,
            NullLogger<ObjectStorageMigrationHostedService>.Instance, bus);
        service.Trigger();

        await bus.Received(1).PublishAsync(
            ClusterChannels.ObjectStorageMigrationTriggered,
            Arg.Any<ClusterSignal>(), Arg.Any<CancellationToken>());
        job.HasPendingTrigger.Should().BeTrue("a trigger asked of this replica wakes the owner's loop when it is the owner");
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Peer_trigger_is_delivered_to_the_local_poll_loop()
    {
        var provider = BuildProviderWithDb(out _);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var bus = Substitute.For<IClusterBus>();
        Func<ClusterSignal, CancellationToken, Task>? received = null;
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.Subscribe<ClusterSignal>(
                ClusterChannels.ObjectStorageMigrationTriggered,
                Arg.Do<Func<ClusterSignal, CancellationToken, Task>>(handler =>
                {
                    received = handler;
                    subscribed.TrySetResult();
                }),
                Arg.Is<Func<CancellationToken, Task>?>(handler => handler == null))
            .Returns(_ => Substitute.For<IDisposable>());
        var job = BuildJob(scopeFactory, new MigrationStatusCache(scopeFactory));
        var service = new ObjectStorageMigrationHostedService(
            scopeFactory, new MigrationStatusCache(scopeFactory), job,
            NullLogger<ObjectStorageMigrationHostedService>.Instance, bus);
        var pollTicks = 0;
        var secondPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.OnPollTickForTests = () =>
        {
            if (Interlocked.Increment(ref pollTicks) >= 2) secondPoll.TrySetResult();
        };

        using var stopping = new CancellationTokenSource();
        var start = service.StartAsync(stopping.Token);
        await subscribed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        received.Should().NotBeNull();
        await received!(new ClusterSignal(), CancellationToken.None);
        await secondPoll.Task.WaitAsync(TimeSpan.FromSeconds(2));
        job.HasPendingTrigger.Should().BeTrue("a trigger asked of a peer reaches the owner's loop too");

        stopping.Cancel();
        await service.StopAsync(CancellationToken.None);
        await start;
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task Poll_loop_continues_after_mid_sweep_lease_cancellation()
    {
        var provider = BuildProviderWithDb(out _);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var service = new ObjectStorageMigrationHostedService(
            scopeFactory, new MigrationStatusCache(scopeFactory), BuildJob(scopeFactory, new MigrationStatusCache(scopeFactory)),
            NullLogger<ObjectStorageMigrationHostedService>.Instance, Substitute.For<IClusterBus>());
        var secondPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var passes = 0;
        service.PollTickForTests = _ =>
        {
            if (Interlocked.Increment(ref passes) == 1)
                throw new OperationCanceledException(new CancellationToken(canceled: true));
            secondPass.TrySetResult();
            return Task.CompletedTask;
        };

        await service.StartAsync(CancellationToken.None);
        try
        {
            service.Trigger();
            await secondPass.Task.WaitAsync(TimeSpan.FromSeconds(2));
            passes.Should().BeGreaterThanOrEqualTo(2);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            await provider.DisposeAsync();
        }
    }

    [Fact]
    public async Task Poll_loop_survives_lease_loss_during_a_loop_tick_and_runs_the_next_pass()
    {
        var provider = BuildProviderWithDb(out _);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var service = new ObjectStorageMigrationHostedService(
            scopeFactory, new MigrationStatusCache(scopeFactory), BuildJob(scopeFactory, new MigrationStatusCache(scopeFactory)),
            NullLogger<ObjectStorageMigrationHostedService>.Instance, Substitute.For<IClusterBus>());
        var lossTickStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterLoss = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var passes = 0;
        service.PollTickForTests = _ =>
        {
            switch (Interlocked.Increment(ref passes))
            {
                case 2:
                    lossTickStarted.TrySetResult();
                    throw new OperationCanceledException(new CancellationToken(canceled: true));
                case 3:
                    afterLoss.TrySetResult();
                    break;
            }

            return Task.CompletedTask;
        };

        await service.StartAsync(CancellationToken.None);
        try
        {
            service.Trigger();
            await lossTickStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            service.Trigger();
            await afterLoss.Task.WaitAsync(TimeSpan.FromSeconds(2));
            passes.Should().BeGreaterThanOrEqualTo(3);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            await provider.DisposeAsync();
        }
    }

    [Fact]
    public async Task Lease_loss_during_the_startup_pass_is_not_an_error_and_the_service_keeps_polling()
    {
        var provider = BuildProviderWithDb(out _);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var logger = new RecordingLogger<ObjectStorageMigrationHostedService>();
        var service = new ObjectStorageMigrationHostedService(
            scopeFactory, new MigrationStatusCache(scopeFactory), BuildJob(scopeFactory, new MigrationStatusCache(scopeFactory)),
            logger, Substitute.For<IClusterBus>());
        var nextPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var passes = 0;
        service.PollTickForTests = _ =>
        {
            if (Interlocked.Increment(ref passes) == 1)
                throw new OperationCanceledException(new CancellationToken(canceled: true));
            nextPass.TrySetResult();
            return Task.CompletedTask;
        };

        await service.StartAsync(CancellationToken.None);
        try
        {
            service.Trigger();
            await nextPass.Task.WaitAsync(TimeSpan.FromSeconds(2));
            logger.Levels.Should().NotContain(LogLevel.Error, "a lost lease is expected churn, not a failed startup");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            await provider.DisposeAsync();
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly List<LogLevel> _levels = [];
        public IReadOnlyList<LogLevel> Levels { get { lock (_levels) return _levels.ToArray(); } }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_levels) _levels.Add(logLevel);
        }
    }

    [Fact]
    public async Task Failed_state_peek_is_retried_on_the_next_poll_tick()
    {
        var provider = BuildProviderWithDb(out _);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        using (var seedScope = scopeFactory.CreateScope())
        {
            Seed(seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>(),
                ObjectStorageMigrationStatus.Done, "db", DateTimeOffset.UtcNow.AddMinutes(-5));
        }

        var sut = new ObjectStorageMigrationHostedService(
            scopeFactory, new MigrationStatusCache(scopeFactory), BuildJob(scopeFactory, new MigrationStatusCache(scopeFactory)),
            NullLogger<ObjectStorageMigrationHostedService>.Instance,
            Substitute.For<IClusterBus>());
        var attempts = 0;
        sut.OnFullPeekForTests = () =>
        {
            attempts++;
            if (attempts == 1) throw new InvalidOperationException("transient peek failure");
        };

        await sut.RunPollTickAsync(CancellationToken.None);
        await sut.RunPollTickAsync(CancellationToken.None);

        attempts.Should().Be(2, "the state version is committed only after a successful peek");
        await provider.DisposeAsync();
    }

    private static ServiceProvider BuildProviderWithDb(out string dbName)
    {
        dbName = $"osmigration-hosted-{Guid.NewGuid():N}";
        var name = dbName;

        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o
            .UseInMemoryDatabase(name)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        services.AddScoped<IRuntimeSettingsStore>(_ => Substitute.For<IRuntimeSettingsStore>());
        return services.BuildServiceProvider();
    }

    private static void Seed(ReeveDbContext db, string status, string activeBackend, DateTimeOffset startedUtc)
    {
        db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
        {
            Id = Guid.NewGuid(),
            SourceBackend = "db",
            TargetBackend = activeBackend,
            Status = status,
            StartedUtc = startedUtc,
            CompletedUtc = ObjectStorageMigrationStatus.IsTerminal(status) ? startedUtc.AddMinutes(1) : null,
        });

        db.RuntimeSettings.Add(new RuntimeSettingsEntity
        {
            Category = MigrationStatusCache.RuntimeSettingsCategory,
            Key = MigrationStatusCache.ActiveBackendKey,
            Value = $"\"{activeBackend}\"",
            Sensitive = false,
            UpdatedUtc = startedUtc,
        });

        db.SaveChanges();
    }

    private static ObjectStorageMigrationJob BuildJob(IServiceScopeFactory scopeFactory, MigrationStatusCache cache) =>
        new(scopeFactory, cache, BuildEngine(scopeFactory, cache), TimeProvider.System, NullLogger<ObjectStorageMigrationJob>.Instance);

    private static ObjectStorageMigrationEngine BuildEngine(IServiceScopeFactory scopeFactory, MigrationStatusCache cache)
    {
        var capProvider = new RegisteredBackendCapProvider(BackendCapReader.CreateForTests(), new[] { "db", "fs", "s3" });
        return new ObjectStorageMigrationEngine(
            scopeFactory,
            cache,
            capProvider,
            Substitute.For<IMigrationFence>(),
            NullLogger<ObjectStorageMigrationEngine>.Instance);
    }

    [Fact]
    public async Task Follower_cache_converges_after_cutover_on_next_poll()
    {
        var provider = BuildProviderWithDb(out _);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        using (var seedScope = scopeFactory.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            Seed(db, ObjectStorageMigrationStatus.Done, activeBackend: "s3", startedUtc: DateTimeOffset.UtcNow.AddMinutes(-5));
        }

        var cache = new MigrationStatusCache(scopeFactory);

        cache.UpdateMigrationStatus(Guid.NewGuid(), ObjectStorageMigrationStatus.Cutover, activeBackend: "db");
        cache.ActiveBackend.Should().Be("db");
        cache.IsMigrationActive.Should().BeTrue();

        var engine = BuildJob(scopeFactory, cache);
        var sut = new ObjectStorageMigrationHostedService(
            scopeFactory,
            cache,
            engine,
            NullLogger<ObjectStorageMigrationHostedService>.Instance,
            Substitute.For<IClusterBus>());

        await sut.RunPollTickAsync(CancellationToken.None);

        cache.ActiveBackend.Should().Be("s3");
        cache.IsMigrationActive.Should().BeFalse();
    }

    [Fact]
    public async Task Unchanged_state_version_skips_the_full_active_state_peek()
    {
        var provider = BuildProviderWithDb(out _);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        using (var seedScope = scopeFactory.CreateScope())
        {
            Seed(seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>(),
                ObjectStorageMigrationStatus.Done, "db", DateTimeOffset.UtcNow.AddMinutes(-5));
        }

        var cache = new MigrationStatusCache(scopeFactory);
        var sut = new ObjectStorageMigrationHostedService(
            scopeFactory, cache, BuildJob(scopeFactory, cache),
            NullLogger<ObjectStorageMigrationHostedService>.Instance,
            Substitute.For<IClusterBus>());
        var fullPeekCount = 0;
        sut.OnFullPeekForTests = () => fullPeekCount++;

        await sut.RunPollTickAsync(CancellationToken.None);
        await sut.RunPollTickAsync(CancellationToken.None);

        fullPeekCount.Should().Be(1);
    }

    [Fact]
    public async Task Follower_cache_stays_active_while_migration_in_flight()
    {
        var provider = BuildProviderWithDb(out _);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        using (var seedScope = scopeFactory.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            Seed(db, ObjectStorageMigrationStatus.ResnapshotInProgress, activeBackend: "db",
                startedUtc: DateTimeOffset.UtcNow.AddMinutes(-1));
        }

        var cache = new MigrationStatusCache(scopeFactory);
        var engine = BuildJob(scopeFactory, cache);
        var sut = new ObjectStorageMigrationHostedService(
            scopeFactory, cache, engine, NullLogger<ObjectStorageMigrationHostedService>.Instance,
            Substitute.For<IClusterBus>());

        await cache.RefreshAsync(CancellationToken.None);

        cache.IsMigrationActive.Should().BeTrue(
            "a row in `resnapshotting` is non-terminal, so the write-lock must be active");
        cache.CurrentMigrationStatus.Should().Be(ObjectStorageMigrationStatus.ResnapshotInProgress);
    }
}
