using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Cluster.Units;
using Reeve.Infrastructure.Tests.Workloads;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class CommandCleanupJobTests
{
    private readonly CountingTime time = new();
    private int scopes;

    private IServiceScopeFactory ScopeFactory()
    {
        var factory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(ReeveDbContext)).Returns(_ => throw new InvalidOperationException("scope reached"));
        scope.ServiceProvider.Returns(services);
        factory.CreateScope().Returns(_ =>
        {
            Interlocked.Increment(ref scopes);
            return scope;
        });
        return factory;
    }

    private static Task UntilAsync(Func<bool> condition) =>
        CountingTime.UntilAsync(condition, "the condition was expected to hold within 30 seconds");

    [Fact]
    public async Task While_owned_the_cleanup_runs_at_the_start_and_every_minute_and_stops_with_the_tenure()
    {
        var job = new CommandCleanupJob(ScopeFactory(), time, NullLogger<CommandCleanupJob>.Instance);
        var host = new JobUnit<CommandCleanupJob>(job, new HeldUnitKinds(), time, NullLogger<JobUnit<CommandCleanupJob>>.Instance);
        var context = new TestOwnedContext(CommandCleanupJob.Key);
        using var stop = new CancellationTokenSource();

        var run = host.OnAcquiredAsync(context, stop.Token);
        await UntilAsync(() => Volatile.Read(ref scopes) == 1 && time.Timers >= 1);
        time.Advance(CommandCleanupJob.CleanupInterval);
        await UntilAsync(() => Volatile.Read(ref scopes) == 2);

        await stop.CancelAsync();
        await host.OnLostAsync(context);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        time.Advance(CommandCleanupJob.CleanupInterval * 3);

        scopes.Should().Be(2, "no pass starts once the tenure ended");
    }

    [Fact]
    public async Task A_cancelled_pass_is_not_logged_as_an_error()
    {
        using var stop = new CancellationTokenSource();
        var factory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(ReeveDbContext)).Returns(_ =>
        {
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        });
        scope.ServiceProvider.Returns(services);
        factory.CreateScope().Returns(scope);
        var logger = new RecordingLogger<CommandCleanupJob>();
        var job = new CommandCleanupJob(factory, time, logger);

        var pass = () => job.RunCleanupAsync(stop.Token);

        await pass.Should().ThrowAsync<OperationCanceledException>();
        logger.Entries.Should().NotContain(entry => entry.Level == LogLevel.Error);
    }
}
