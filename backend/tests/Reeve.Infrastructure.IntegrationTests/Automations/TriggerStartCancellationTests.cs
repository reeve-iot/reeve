using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Application.Telemetry;
using Reeve.Application.Workflows;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.IntegrationTests;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class TriggerStartCancellationTests
{
    private sealed class PrivateMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _created = [];

        public IReadOnlyList<Meter> Created => _created;

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            _created.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in _created)
                meter.Dispose();
        }
    }

    [Fact]
    public async Task Own_token_cancellation_does_not_log_error_or_warning()
    {
        using var cancellation = new CancellationTokenSource();
        var logger = new RecordingLogger<TriggerSyncRunner>();
        Func<Task> act = async () => await RunAsync(cancellation, token =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(token);
        }, logger: logger);

        await act.Should().ThrowAsync<OperationCanceledException>();
        logger.Entries.Where(entry => entry.Level is LogLevel.Error or LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task External_cancellation_still_logs_error()
    {
        using var cancellation = new CancellationTokenSource();
        var logger = await RunAsync(cancellation, _ => throw new OperationCanceledException());

        logger.Entries.Count(entry => entry.Level == LogLevel.Error).Should().Be(1);
    }

    [Fact]
    public async Task Ordinary_start_failure_still_logs_error()
    {
        using var cancellation = new CancellationTokenSource();
        var logger = await RunAsync(cancellation, _ => throw new InvalidOperationException());

        logger.Entries.Count(entry => entry.Level == LogLevel.Error).Should().Be(1);
    }

    [Fact]
    public async Task Own_token_cancellation_disposes_the_trigger_and_stops_the_cycle()
    {
        using var cancellation = new CancellationTokenSource();
        var startCount = 0;
        var disposeCount = 0;
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new RecordingLogger<TriggerSyncRunner>();

        Func<Task> act = async () => await RunAsync(cancellation, token =>
        {
            startCount++;
            cancellation.Cancel();
            throw new OperationCanceledException(token);
        }, triggerCount: 2, onDispose: () =>
        {
            Interlocked.Increment(ref disposeCount);
            disposed.TrySetResult();
        }, logger: logger);

        await act.Should().ThrowAsync<OperationCanceledException>();
        // The cancellation can end the wait before the start task has finished; the runner then disposes the
        // trigger once that task ends, on its own, as it does in the host (no synchronization context there either).
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        logger.Entries.Where(entry => entry.Level is LogLevel.Error or LogLevel.Warning).Should().BeEmpty();
        Volatile.Read(ref disposeCount).Should().Be(1);
        startCount.Should().Be(1);
    }

    private static async Task<RecordingLogger<TriggerSyncRunner>> RunAsync(
        CancellationTokenSource cancellation,
        Action<CancellationToken> start,
        int triggerCount = 1,
        Action? onDispose = null,
        RecordingLogger<TriggerSyncRunner>? logger = null)
    {
        await using var db = TestDbContextFactory.Create($"trigger-start-cancel-{Guid.NewGuid():N}");
        var automationId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var now = DateTimeOffset.UtcNow;
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Test workflow", null, "{}", null, null, true, userId, now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(automationId, "Test", null, workflow.Id, null, true, false,
            userId, now);
        db.Automations.Add(automation);
        for (var index = 0; index < triggerCount; index++)
            db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automationId, "TestTrigger", "{}", true, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(ReeveDbContext)).Returns(db);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(scope);

        var plugin = Substitute.For<ITriggerPlugin>();
        plugin.StartAsync(Arg.Any<TriggerContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                start(call.Arg<CancellationToken>());
                return Task.CompletedTask;
            });
        plugin.DisposeAsync().Returns(_ =>
        {
            onDispose?.Invoke();
            return ValueTask.CompletedTask;
        });
        var factory = Substitute.For<ITriggerPluginFactory>();
        factory.TriggerTypeId.Returns("TestTrigger");
        factory.Create(Arg.Any<IReadOnlyDictionary<string, string>>()).Returns(plugin);

        var dispatcher = new TriggerRunDispatcher(
            Options.Create(new TriggerRunOptions { MaxConcurrent = 1, QueueCapacity = 1 }),
            new DomainMetrics(new PrivateMeterFactory()), NullLogger<TriggerRunDispatcher>.Instance);
        await dispatcher.StartAsync(CancellationToken.None);
        logger ??= new RecordingLogger<TriggerSyncRunner>();
        var runner = new TriggerSyncRunner(scopes, new TriggerPluginRegistry([factory], []),
            Substitute.For<IWorkflowEngine>(), TestTriggerSync.Reloader(), new SafeModeState(false, null),
            logger, dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(scopes),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopes), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        try
        {
            await runner.RunCycleAsync(cancellation.Token);
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
            dispatcher.Dispose();
        }

        return logger;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add(new LogEntry(logLevel));

        public sealed record LogEntry(LogLevel Level);
    }
}
