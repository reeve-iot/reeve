using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

public sealed class ObjectStorageMigrationJobTests
{
    [Theory]
    [InlineData(ObjectStorageMigrationStatus.Pending)]
    [InlineData(ObjectStorageMigrationStatus.Cutover)]
    public async Task A_postponed_claim_or_cutover_wakes_the_loop_again_after_its_backoff(string status)
    {
        await using var provider = BuildProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        Seed(scopeFactory, status);
        var clock = new FakeTimeProvider();
        var timers = new TimerSignalingClock(clock);
        var sut = BuildJob(scopeFactory, timers);

        var pass = sut.RunPassAsync(new TestOwnedContext(), CancellationToken.None);
        await timers.NextTimer(TimeSpan.FromSeconds(30));
        sut.HasPendingTrigger.Should().BeFalse();
        clock.Advance(TimeSpan.FromSeconds(2));
        pass.IsCompleted.Should().BeFalse();
        clock.Advance(TimeSpan.FromSeconds(1));
        await pass;

        sut.TryConsumePendingTrigger().Should().BeTrue("a postponed drain wakes the loop after its backoff");
    }

    [Fact]
    public async Task Postponed_passes_back_off_exponentially_and_reset_after_a_completed_one()
    {
        await using var provider = BuildProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        Seed(scopeFactory, ObjectStorageMigrationStatus.Pending);
        var clock = new FakeTimeProvider();
        var timers = new TimerSignalingClock(clock);
        var sut = BuildJob(scopeFactory, timers);
        var context = new TestOwnedContext();

        var first = sut.RunPassAsync(context, CancellationToken.None);
        await timers.NextTimer(TimeSpan.FromSeconds(30));
        clock.Advance(TimeSpan.FromSeconds(3));
        await first;
        sut.TryConsumePendingTrigger().Should().BeTrue();

        var second = sut.RunPassAsync(context, CancellationToken.None);
        await timers.NextTimer(TimeSpan.FromSeconds(30));
        clock.Advance(TimeSpan.FromSeconds(3));
        second.IsCompleted.Should().BeFalse("the second postponed attempt waits six seconds");
        clock.Advance(TimeSpan.FromSeconds(3));
        await second;
        sut.TryConsumePendingTrigger().Should().BeTrue();

        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var migration = await db.ObjectStorageMigrations.SingleAsync();
            migration.Status = ObjectStorageMigrationStatus.Done;
            migration.CompletedUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        await sut.RunPassAsync(context, CancellationToken.None);
        sut.HasPendingTrigger.Should().BeFalse("a completed attempt does not schedule another pass");

        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var migration = await db.ObjectStorageMigrations.SingleAsync();
            migration.Status = ObjectStorageMigrationStatus.Pending;
            migration.CompletedUtc = null;
            await db.SaveChangesAsync();
        }

        var reset = sut.RunPassAsync(context, CancellationToken.None);
        await timers.NextTimer(TimeSpan.FromSeconds(30));
        clock.Advance(TimeSpan.FromSeconds(3));
        await reset.WaitAsync(TimeSpan.FromSeconds(30));
        sut.TryConsumePendingTrigger().Should().BeTrue("completion resets the next postponement to three seconds");
    }

    [Fact]
    public async Task The_loop_ends_when_the_tenure_stops()
    {
        await using var provider = BuildProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var sut = BuildJob(scopeFactory, new FakeTimeProvider());
        using var stop = new CancellationTokenSource();

        var run = sut.RunAsync(new TestOwnedContext(), stop.Token);
        await stop.CancelAsync();

        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class TimerSignalingClock(FakeTimeProvider inner) : TimeProvider
    {
        private readonly Channel<bool> created = Channel.CreateUnbounded<bool>();

        public async Task NextTimer(TimeSpan bound) => await created.Reader.ReadAsync().AsTask().WaitAsync(bound);

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            created.Writer.TryWrite(true);
            return timer;
        }
    }

    private static ObjectStorageMigrationJob BuildJob(IServiceScopeFactory scopeFactory, TimeProvider clock)
    {
        var cache = new MigrationStatusCache(scopeFactory);
        var engine = new ObjectStorageMigrationEngine(
            scopeFactory,
            cache,
            new RegisteredBackendCapProvider(BackendCapReader.CreateForTests(), new[] { "db", "fs", "s3" }),
            Substitute.For<IMigrationFence>(),
            NullLogger<ObjectStorageMigrationEngine>.Instance)
        {
            DrainForTests = (_, _) => Task.FromResult(false),
        };
        return new ObjectStorageMigrationJob(scopeFactory, cache, engine, clock, NullLogger<ObjectStorageMigrationJob>.Instance);
    }

    private static ServiceProvider BuildProvider()
    {
        var name = $"osmigration-job-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o
            .UseInMemoryDatabase(name)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        services.AddScoped<IRuntimeSettingsStore>(_ => Substitute.For<IRuntimeSettingsStore>());
        return services.BuildServiceProvider();
    }

    private static void Seed(IServiceScopeFactory scopeFactory, string status)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
        {
            Id = Guid.NewGuid(),
            SourceBackend = "db",
            TargetBackend = "db",
            Status = status,
            StartedUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
        });
        db.SaveChanges();
    }
}
