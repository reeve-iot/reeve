using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class TriggerRunModeDispatchTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly List<BlockRun> _runs = [];
    private readonly List<string> _decisions = [];
    private TriggerRunDispatcher _dispatcher = null!;
    private WorkflowEngine? _engine;

    public async ValueTask InitializeAsync() => _dispatcher = await TestTriggerRunDispatcher.StartedAsync(maxConcurrent: 2);

    public async ValueTask DisposeAsync()
    {
        foreach (var run in Runs()) run.Release();
        await _dispatcher.StopAndDisposeAsync();
        _engine?.Dispose();
    }

    [Fact]
    public async Task Single_skips_a_second_fire_while_the_first_run_is_still_going()
    {
        var fire = await ArmAsync(nameof(Single_skips_a_second_fire_while_the_first_run_is_still_going), WorkflowMode.Single);

        await fire.FireAsync(null, null, CancellationToken.None);
        var first = await WaitForRunAsync(0);

        await fire.FireAsync(null, null, CancellationToken.None);
        await WaitForDecisionAsync("skipped");
        first.Release();
        await _dispatcher.RunsFinishedAsync();

        Runs().Should().ContainSingle("Single skips a fire that arrives while its run is in progress");
    }

    [Fact]
    public async Task Restart_cancels_the_running_run_for_the_second_fire()
    {
        var fire = await ArmAsync(nameof(Restart_cancels_the_running_run_for_the_second_fire), WorkflowMode.Restart);

        await fire.FireAsync(null, null, CancellationToken.None);
        var first = await WaitForRunAsync(0);

        await fire.FireAsync(null, null, CancellationToken.None);
        var second = await WaitForRunAsync(1);

        first.Cancelled.IsCompleted.Should().BeTrue("Restart cancels the running run before the new one starts");
        second.Release();
        await _dispatcher.RunsFinishedAsync();
        Runs().Should().HaveCount(2);
    }

    private async Task<TriggerContext> ArmAsync(string dbName, WorkflowMode mode)
    {
        var db = TestDbContextFactory.Create(dbName);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;

        var workflow = SeededWorkflow.New(Guid.NewGuid(), dbName, null,
            JsonSerializer.Serialize(new
            {
                nodes = new object[]
                {
                    new { id = "wf-in", blockTypeId = "WorkflowInput" },
                    new { id = "sleep", blockTypeId = "blocking-block" },
                },
                edges = new object[] { new { id = "c1", sourceNodeId = "wf-in", targetNodeId = "sleep" } },
            }), null, null, true, userId, now);
        workflow.ConfigureConcurrency(mode, maxConcurrentRuns: 1, maxQueuedRuns: 0, WorkflowOverflowBehavior.Drop, now);
        await db.SeedWorkflowAsync(workflow);

        var automation = new Automation(Guid.NewGuid(), dbName, null, workflow.Id, null, true, false, userId, now);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, "DeviceEvent", "{}", true, now));
        await db.SaveChangesAsync();

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(_ =>
        {
            var provider = Substitute.For<IServiceProvider>();
            WorkflowContextForTests.ServedBy(provider, TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false));
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            return scope;
        });

        var blockFactory = Substitute.For<IWorkflowBlockFactory>();
        blockFactory.BlockTypeId.Returns("blocking-block");
        blockFactory.DisplayName.Returns("Blocking");
        blockFactory.Create().Returns(_ => new BlockingPlugin(this));

        _engine = TestWorkflowEngine.Create(
            scopeFactory, new WorkflowBlockRegistry([blockFactory], [], true), NullLoggerFactory.Instance,
            RecordingMetrics(), Substitute.For<IWorkflowNodeObserver>(),
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.WorkflowOptions()));

        TriggerContext? captured = null;
        var plugin = Substitute.For<ITriggerPlugin>();
        plugin.StartAsync(Arg.Any<TriggerContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured = call.Arg<TriggerContext>();
                return Task.CompletedTask;
            });
        var triggerFactory = Substitute.For<ITriggerPluginFactory>();
        triggerFactory.TriggerTypeId.Returns("DeviceEvent");
        triggerFactory.Create(Arg.Any<IReadOnlyDictionary<string, string>>()).Returns(plugin);

        var runner = new TriggerSyncRunner(
            scopeFactory, new TriggerPluginRegistry([triggerFactory], []), _engine,
            TestTriggerSync.Reloader(), new SafeModeState(false, null),
            NullLogger<TriggerSyncRunner>.Instance, _dispatcher, TestWakeSource.Over(), TestTriggerSync.Gate(scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new Reeve.Infrastructure.Cluster.ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.DatabaseSource(scopeFactory), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());
        await runner.RunCycleAsync(CancellationToken.None);

        captured.Should().NotBeNull("the runner must have armed the trigger");
        return captured!;
    }

    private IWorkflowMetrics RecordingMetrics()
    {
        var metrics = Substitute.For<IWorkflowMetrics>();
        metrics.When(m => m.RecordSupersession(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>()))
            .Do(call =>
            {
                lock (_decisions) _decisions.Add(call.ArgAt<string>(2));
            });
        return metrics;
    }

    private async Task WaitForDecisionAsync(string outcome)
    {
        var deadline = DateTimeOffset.UtcNow + Patience;
        while (true)
        {
            lock (_decisions)
            {
                if (_decisions.Contains(outcome)) return;
            }

            DateTimeOffset.UtcNow.Should().BeBefore(deadline, $"the coordinator should have decided {outcome}");
            await Task.Delay(20);
        }
    }

    private async Task<BlockRun> WaitForRunAsync(int index)
    {
        var deadline = DateTimeOffset.UtcNow + Patience;
        while (Runs().Count <= index)
        {
            DateTimeOffset.UtcNow.Should().BeBefore(deadline, $"run #{index + 1} should have started");
            await Task.Delay(20);
        }

        return Runs()[index];
    }

    private List<BlockRun> Runs()
    {
        lock (_runs) return [.. _runs];
    }

    private sealed class BlockRun
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CancelledSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Cancelled => CancelledSource.Task;

        public Task Released => _release.Task;

        public void Release() => _release.TrySetResult();
    }

    private sealed class BlockingPlugin(TriggerRunModeDispatchTests owner) : IWorkflowBlockPlugin
    {
        public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs,
            WorkflowBlockContext context,
            CancellationToken cancellationToken)
        {
            var run = new BlockRun();
            lock (owner._runs) owner._runs.Add(run);
            try
            {
                await run.Released.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                run.CancelledSource.TrySetResult();
                throw;
            }

            return new Dictionary<string, object?>();
        }
    }
}
