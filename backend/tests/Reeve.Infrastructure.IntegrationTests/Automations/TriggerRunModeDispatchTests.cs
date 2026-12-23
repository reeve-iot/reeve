using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.IntegrationTests.Automations.Fires;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class TriggerRunModeDispatchTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly Channel<BlockRun> _begun = Channel.CreateUnbounded<BlockRun>();
    private ReeveDbContext _db = null!;
    private ServiceProvider _services = null!;
    private WorkflowEngine _engine = null!;
    private EngineAutomationRunStarts _runs = null!;
    private AutomationFires _fires = null!;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDbContextFactory.CreateAsync();
        _services = FiresForTests.Services(_db.Database.GetConnectionString()!);
        var scopes = _services.GetRequiredService<IServiceScopeFactory>();

        var blockFactory = SubstituteBlockFactory.Create();
        blockFactory.BlockTypeId.Returns("blocking-block");
        blockFactory.DisplayName.Returns("Blocking");
        blockFactory.Create().Returns(_ => new BlockingPlugin(_begun.Writer));

        _engine = TestWorkflowEngine.Create(
            scopes, new WorkflowBlockRegistry([blockFactory], [], true), NullLoggerFactory.Instance, TestDomainMetrics.Create(),
            Substitute.For<IWorkflowExecutionNotifier>(), Options.Create(new WorkflowOptions()));
        _runs = FiresForTests.RunStartsOn(_engine, scopes);
        _fires = FiresForTests.Over(scopes, _runs);
    }

    public async ValueTask DisposeAsync()
    {
        _fires.Dispose();
        _engine.Dispose();
        await _services.DisposeAsync();
        await _db.DisposeAsync();
    }

    [Fact]
    public async Task Single_skips_a_second_fire_while_the_first_run_is_still_going()
    {
        var fire = await FireOfAsync(WorkflowMode.Single);

        (await _fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.Started);
        var first = await NextRunAsync();

        (await _fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.NotStarted);
        first.Release();
        await _runs.StopAsync(CancellationToken.None).WaitAsync(Patience);

        _begun.Reader.TryRead(out _).Should().BeFalse("Single skips a fire that arrives while its run is in progress");
        first.Cancelled.IsCompleted.Should().BeFalse("the run in progress goes on");
    }

    [Fact]
    public async Task Restart_cancels_the_running_run_for_the_second_fire()
    {
        var fire = await FireOfAsync(WorkflowMode.Restart);

        await _fires.FireAsync(fire, CancellationToken.None);
        var first = await NextRunAsync();

        (await _fires.FireAsync(fire, CancellationToken.None)).Should().Be(AutomationFireResult.Started);
        var second = await NextRunAsync();

        await first.Cancelled.WaitAsync(Patience);
        second.Release();
        await _runs.StopAsync(CancellationToken.None).WaitAsync(Patience);
        _begun.Reader.TryRead(out _).Should().BeFalse();
        second.Cancelled.IsCompleted.Should().BeFalse();
    }

    private async Task<AutomationFire> FireOfAsync(WorkflowMode mode)
    {
        const string definition =
            """
            {"nodes":[{"id":"wf-in","blockTypeId":"WorkflowInput"},{"id":"sleep","blockTypeId":"blocking-block"}],
             "edges":[{"id":"c1","sourceNodeId":"wf-in","targetNodeId":"sleep"}]}
            """;
        var workflow = await FireSeed.WorkflowAsync(_db, Guid.NewGuid(), definition, mode);
        var trigger = await FireSeed.TriggerAsync(_db, workflow, BuiltInTriggerTypes.DeviceEvent, "{}");
        return new AutomationFire(
            trigger.AutomationId, trigger.Id, trigger.TriggerTypeId, trigger.ConfigurationJson, DateTimeOffset.UtcNow, null, null, null);
    }

    private async Task<BlockRun> NextRunAsync() => await _begun.Reader.ReadAsync().AsTask().WaitAsync(Patience);

    private sealed class BlockRun
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CancelledSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Cancelled => CancelledSource.Task;

        public Task Released => _release.Task;

        public void Release() => _release.TrySetResult();
    }

    private sealed class BlockingPlugin(ChannelWriter<BlockRun> begun) : IWorkflowBlockPlugin
    {
        public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs,
            WorkflowBlockContext context,
            CancellationToken cancellationToken)
        {
            var run = new BlockRun();
            begun.TryWrite(run);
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
