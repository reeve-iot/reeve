using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class DiscoveryCleanupJobTests
{
    private sealed class FixedClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; } = new(2026, 7, 14, 12, 0, 0, TimeSpan.Zero);
    }

    private readonly CountingTime time = new();
    private readonly IObjectStorage storage = Substitute.For<IObjectStorage>();
    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private int scopes;

    private DiscoveryCleanupJob Job()
    {
        var provider = Substitute.For<IObjectStorageProvider>();
        provider.ForCore(Arg.Any<string>()).Returns(storage);
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(ReeveDbContext)).Returns(db);
        services.GetService(typeof(IObjectStorageProvider)).Returns(provider);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(services);
        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(_ =>
        {
            Interlocked.Increment(ref scopes);
            return scope;
        });
        return new DiscoveryCleanupJob(
            factory, Options.Create(new DiscoveryOptions()), NullLogger<DiscoveryCleanupJob>.Instance, new FixedClock(), time);
    }

    private static Task UntilAsync(Func<bool> condition) =>
        CountingTime.UntilAsync(condition, "the condition was expected to hold within 30 seconds");

    [Fact]
    public async Task While_owned_the_cleanup_runs_at_the_start_and_every_day_and_stops_with_the_tenure()
    {
        var run = new OwnedJobRun<DiscoveryCleanupJob>(Job(), time, DiscoveryCleanupJob.Key);
        await UntilAsync(() => Volatile.Read(ref scopes) == 1 && time.Timers >= 1);
        time.Advance(DiscoveryCleanupJob.CleanupInterval);
        await UntilAsync(() => Volatile.Read(ref scopes) == 2);

        await run.LoseAsync();
        time.Advance(DiscoveryCleanupJob.CleanupInterval * 3);

        scopes.Should().Be(2, "no pass starts once the tenure ended");
    }

    [Fact]
    public async Task A_refused_tenure_check_deletes_neither_the_stored_metadata_nor_the_row()
    {
        db.DiscoveredCandidates.Add(new DiscoveredCandidate(
            Guid.NewGuid(), "mdns", "expired-device", null,
            new FixedClock().UtcNow.AddDays(-2), new FixedClock().UtcNow.AddDays(-2), new FixedClock().UtcNow.AddDays(-1)));
        await db.SaveChangesAsync();
        var context = new TestOwnedContext(DiscoveryCleanupJob.Key);
        context.Revoke();

        var pass = () => Job().RunCleanupAsync(context, CancellationToken.None);

        await pass.Should().ThrowAsync<OwnershipLostException>("a loss ends the loop instead of being logged and retried");
        await storage.DidNotReceiveWithAnyArgs().DeleteAsync(default!, default);
        (await db.DiscoveredCandidates.CountAsync()).Should().Be(1);
    }
}
