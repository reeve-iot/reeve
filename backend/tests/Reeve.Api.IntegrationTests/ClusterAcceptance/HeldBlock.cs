using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class HeldRun(string replicaId, Guid executionId, long enteredAt)
{
    private readonly object sync = new();
    private readonly List<long> ticks = [];
    private readonly List<long> dispatches = [];
    private long cancelled;
    private long exited;

    public string ReplicaId { get; } = replicaId;

    public Guid ExecutionId { get; } = executionId;

    public long EnteredAt { get; } = enteredAt;

    public IReadOnlyList<long> Ticks
    {
        get
        {
            lock (sync)
            {
                return [.. ticks];
            }
        }
    }

    public IReadOnlyList<long> Dispatches
    {
        get
        {
            lock (sync)
            {
                return [.. dispatches];
            }
        }
    }

    public long? CancelledAt => Read(ref cancelled);

    public long? ExitedAt => Read(ref exited);

    internal void Tick(bool dispatched)
    {
        var at = Stopwatch.GetTimestamp();
        lock (sync)
        {
            ticks.Add(at);
            if (dispatched)
            {
                dispatches.Add(at);
            }
        }
    }

    internal void Cancelled() => Interlocked.CompareExchange(ref cancelled, Stopwatch.GetTimestamp(), 0);

    internal void Exited() => Interlocked.CompareExchange(ref exited, Stopwatch.GetTimestamp(), 0);

    private static long? Read(ref long at) => Interlocked.Read(ref at) is var value and not 0 ? value : null;
}

internal sealed class RunJournal
{
    public static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(200);

    public static readonly TimeSpan CancelTime = TimeSpan.FromSeconds(1);

    private readonly object sync = new();
    private readonly List<HeldRun> runs = [];
    private readonly HashSet<Guid> finishing = [];
    private volatile bool finishAll;

    internal bool TeardownHeld { get; set; }

    internal IReadOnlyList<HeldRun> Runs
    {
        get
        {
            lock (sync)
            {
                return [.. runs];
            }
        }
    }

    internal async Task<HeldRun> FirstAsync(Func<HeldRun, bool> which, string because, TimeSpan? bound = null)
    {
        HeldRun? found = null;
        await Waits.UntilAsync(() => (found = Runs.FirstOrDefault(which)) is not null, because, bound);
        return found!;
    }

    internal void Finish(HeldRun run)
    {
        lock (sync)
        {
            finishing.Add(run.ExecutionId);
        }
    }

    internal void FinishAll() => finishAll = true;

    internal HeldRun Enter(string replicaId, Guid executionId)
    {
        var run = new HeldRun(replicaId, executionId, Stopwatch.GetTimestamp());
        lock (sync)
        {
            runs.Add(run);
        }

        return run;
    }

    internal bool Finishes(HeldRun run)
    {
        if (finishAll)
        {
            return true;
        }

        lock (sync)
        {
            return finishing.Contains(run.ExecutionId);
        }
    }
}

internal sealed class HeldBlockFactory(IServiceProvider host, string blockTypeId, RunJournal journal) : IWorkflowBlockFactory
{
    private readonly string replicaId = host.GetRequiredService<IOptions<ClusterOptions>>().Value.ReplicaId!;

    public Guid? DispatchTo { get; set; }

    internal RunJournal Journal => journal;

    internal IServiceProvider Host => host;

    internal string ReplicaId => replicaId;

    public string BlockTypeId { get; } = blockTypeId;

    public string DisplayName => BlockTypeId;

    public string Description => string.Empty;

    public string Category => "test";

    public bool IsIdempotent => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IWorkflowBlockPlugin Create() => new Held(this);

    private sealed class Held(HeldBlockFactory owner) : IWorkflowBlockPlugin
    {
        public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            var run = owner.Journal.Enter(owner.ReplicaId, context.ExecutionId);
            var plugins = owner.Host.GetRequiredService<IPluginInstanceManager>();
            try
            {
                while (!owner.Journal.Finishes(run))
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        run.Cancelled();
                        var stopAt = Stopwatch.GetTimestamp() + (long)(RunJournal.CancelTime.TotalSeconds * Stopwatch.Frequency);
                        while (owner.Journal.TeardownHeld ? !owner.Journal.Finishes(run) : Stopwatch.GetTimestamp() < stopAt)
                        {
                            Step(run, plugins);
                            await Task.Delay(RunJournal.TickInterval, CancellationToken.None);
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    Step(run, plugins);
                    await Task.Delay(RunJournal.TickInterval, CancellationToken.None);
                }

                return new Dictionary<string, object?>();
            }
            finally
            {
                run.Exited();
            }
        }

        private void Step(HeldRun run, IPluginInstanceManager plugins) =>
            run.Tick(owner.DispatchTo is { } instance && plugins.GetInputPlugin(instance) is not null);
    }
}

internal sealed class HeldWorkflow : IDisposable
{
    private readonly List<(WorkflowBlockRegistry Registry, HeldBlockFactory Block)> registered = [];
    private readonly List<Task> triggers = [];

    private HeldWorkflow(string blockTypeId, RunJournal journal)
    {
        BlockTypeId = blockTypeId;
        Journal = journal;
    }

    public string BlockTypeId { get; }

    public RunJournal Journal { get; }

    public Guid WorkflowId { get; private set; }

    private string Definition { get; set; } = string.Empty;

    private string Mode { get; set; } = "Single";

    public string BudgetKey => $"WorkflowRunBudget_{WorkflowId:N}";

    public static TimeSpan HeartbeatOf(IServiceProvider host) =>
        host.GetRequiredService<ReeveWorkflow.EntityFrameworkCore.WorkflowEngineOptions>().RunHeartbeatInterval!.Value;

    public static async Task<HeldWorkflow> CreateAsync(
        ClusterAcceptanceFactory factory, Guid? dispatchTo = null, string mode = "Single", int maxConcurrentRuns = 1)
    {
        var held = new HeldWorkflow($"acceptance.held.{Guid.NewGuid():N}", new RunJournal());
        foreach (var host in factory.Hosts)
        {
            var block = new HeldBlockFactory(host, held.BlockTypeId, held.Journal) { DispatchTo = dispatchTo };
            var registry = host.GetRequiredService<WorkflowBlockRegistry>();
            registry.ReplaceOwnedBlocks(block.BlockTypeId, [block]);
            held.registered.Add((registry, block));
        }

        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "start", blockTypeId = "WorkflowInput", configuration = new { } },
                new { id = "held", blockTypeId = held.BlockTypeId, configuration = new { timeoutSeconds = 86_400, retryEnabled = false } },
            },
            edges = new[] { new { id = "only", sourceNodeId = "start", targetNodeId = "held" } },
        });
        using var client = factory.CreateClient();
        var created = await client.PostAsJsonAsync("api/workflows", new CreateWorkflowRequest(
            $"Held {mode}", null, SeededWorkflow.WellFormed(definition), null, null, Mode: mode, MaxConcurrentRuns: maxConcurrentRuns));
        created.EnsureSuccessStatusCode();
        held.WorkflowId = (await created.Content.ReadCreatedWorkflowAsync()).Id;
        (held.Definition, held.Mode) = (definition, mode);
        return held;
    }

    public async Task<HttpResponseMessage> SetLimitAsync(ClusterAcceptanceFactory factory, int maxConcurrentRuns)
    {
        using var client = factory.CreateClient();
        return await client.PutAsJsonAsync($"api/workflows/{WorkflowId}", new UpdateWorkflowRequest(
            $"Held {Mode}", null, SeededWorkflow.WellFormed(Definition), null, null, Mode: Mode, MaxConcurrentRuns: maxConcurrentRuns));
    }

    public Task TriggerOn(IServiceProvider host)
    {
        var engine = host.GetRequiredService<WorkflowEngine>();
        var run = Task.Run(() => engine.ExecuteAsync(WorkflowId, fire: null, inputParameters: null));
        lock (triggers)
        {
            triggers.Add(run);
        }

        return run;
    }

    public Task TriggerOnEach(IEnumerable<IServiceProvider> hosts) => Task.WhenAll(hosts.Select(TriggerOn).ToArray());

    public static Task WaitDecidedAsync(Task triggers, TimeSpan bound) => Task.WhenAny(triggers, Task.Delay(bound));

    public async Task<HeldRun> TriggerUntilAsync(
        Func<IReadOnlyList<IServiceProvider>> hosts, Func<HeldRun, bool> which, string because, TimeSpan bound, CancellationToken stop = default)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cancellation.CancelAfter(bound);
        HeldRun? found;
        while ((found = Journal.Runs.FirstOrDefault(which)) is null)
        {
            foreach (var host in hosts())
            {
                _ = TriggerOn(host);
            }

            try
            {
                await Task.Delay(ConnectionHolder.RetryInterval, cancellation.Token);
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                throw new TimeoutException($"Not within {bound.TotalSeconds:0} s: {because}.");
            }
        }

        return found;
    }

    public async Task EndAsync(TimeSpan bound)
    {
        Journal.FinishAll();
        Task[] pending;
        lock (triggers)
        {
            pending = [.. triggers];
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(bound);
        }
        catch (Exception)
        {
        }
    }

    public void Dispose()
    {
        foreach (var (registry, block) in registered)
        {
            registry.RemoveOwnedBlocks(block.BlockTypeId, [block.BlockTypeId]);
        }
    }
}
