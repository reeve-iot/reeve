using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.Core;
using Reeve.Cluster;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

public sealed class ObjectStorageMigrationRefusalTests
{
    private static (ObjectStorageMigrationEngine Engine, IServiceScopeFactory Scopes, LevelLog Log) Build(Exception fault, params Exception[] thenFaults)
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(_ => throw fault, thenFaults.Select(f => (Func<CallInfo, IServiceScope>)(_ => throw f)).ToArray());
        var log = new LevelLog();
        var engine = new ObjectStorageMigrationEngine(
            scopes,
            TestObjectStorageHelpers.CreateInactiveCache(),
            Substitute.For<IObjectStorageBackendCapProvider>(),
            Substitute.For<IMigrationFence>(),
            log);
        return (engine, scopes, log);
    }

    [Fact]
    public async Task A_refused_tenure_ends_the_pass_quietly_and_writes_no_failure()
    {
        var (engine, scopes, log) = Build(new OwnershipLostException());

        var outcome = await engine.RunAsync(Guid.NewGuid(), new TestOwnedContext(), CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.OwnershipLost);
        scopes.Received(1).CreateScope();
        log.Levels.Should().NotContain(LogLevel.Error).And.NotContain(LogLevel.Warning);
    }

    [Fact]
    public async Task An_unknown_commit_ends_the_pass_without_a_failure_and_asks_for_a_retry()
    {
        var (engine, scopes, log) = Build(new CommitOutcomeUnknownException());

        var outcome = await engine.RunAsync(Guid.NewGuid(), new TestOwnedContext(), CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.Postponed, "the retry re-reads the row, which is how the outcome becomes known");
        scopes.Received(1).CreateScope();
        log.Levels.Should().NotContain(LogLevel.Error);
    }

    [Fact]
    public async Task A_refused_transaction_timeout_setting_leaves_the_migration_resumable_and_says_so_once()
    {
        var (engine, scopes, log) = Build(new ClusterConfigurationException(ClusterConfigurationReason.TransactionTimeoutNotZero, "transaction_timeout is 30s"));

        var outcome = await engine.RunAsync(Guid.NewGuid(), new TestOwnedContext(), CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.Completed);
        scopes.Received(1).CreateScope();
        log.Levels.Count(level => level == LogLevel.Error).Should().Be(1, "a failure write would be refused for the same reason and log again");
    }

    [Fact]
    public async Task Any_other_error_still_marks_the_migration_failed()
    {
        var (engine, scopes, _) = Build(new InvalidOperationException("boom"));

        var outcome = await engine.RunAsync(Guid.NewGuid(), new TestOwnedContext(), CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.Completed);
        scopes.Received(2).CreateScope();
    }

    [Fact]
    public async Task A_timeout_of_the_object_store_client_is_a_failed_migration_not_the_stop()
    {
        var (engine, scopes, _) = Build(new TaskCanceledException("the target did not answer"));

        var outcome = await engine.RunAsync(Guid.NewGuid(), new TestOwnedContext(), CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.Completed);
        scopes.Received(2).CreateScope();
    }

    [Fact]
    public async Task A_failure_write_refused_by_the_tenure_is_not_logged_as_an_error()
    {
        var (engine, scopes, log) = Build(new InvalidOperationException("boom"), new OwnershipLostException());

        var outcome = await engine.RunAsync(Guid.NewGuid(), new TestOwnedContext(), CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.Completed);
        scopes.Received(2).CreateScope();
        log.Levels.Count(level => level == LogLevel.Error).Should().Be(1, "only the error itself; the refused failure write is not a second one");
    }

    [Fact]
    public async Task A_stop_propagates_and_writes_nothing()
    {
        var (engine, scopes, _) = Build(new OperationCanceledException());
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();

        var run = () => engine.RunAsync(Guid.NewGuid(), new TestOwnedContext(), stop.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        scopes.Received(1).CreateScope();
    }

    private sealed class LevelLog : ILogger<ObjectStorageMigrationEngine>
    {
        private readonly List<LogLevel> levels = [];

        public IReadOnlyList<LogLevel> Levels
        {
            get
            {
                lock (levels)
                {
                    return [.. levels];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (levels)
            {
                levels.Add(logLevel);
            }
        }
    }
}
