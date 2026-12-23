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

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class HeldRun(string replicaId, Guid executionId, long enteredAt)
{
    private long cancelled;
    private long exited;

    public string ReplicaId { get; } = replicaId;

    public Guid ExecutionId { get; } = executionId;

    public long EnteredAt { get; } = enteredAt;

    public long? CancelledAt => Read(ref cancelled);

    public long? ExitedAt => Read(ref exited);

    internal void Cancelled() => Interlocked.CompareExchange(ref cancelled, Stopwatch.GetTimestamp(), 0);

    internal void Exited() => Interlocked.CompareExchange(ref exited, Stopwatch.GetTimestamp(), 0);

    private static long? Read(ref long at) => Interlocked.Read(ref at) is var value and not 0 ? value : null;
}

internal sealed class RunJournal
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    private readonly object sync = new();
    private readonly List<HeldRun> runs = [];
    private readonly HashSet<Guid> finishing = [];
    private volatile bool finishAll;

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

    internal RunJournal Journal => journal;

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
            try
            {
                while (!owner.Journal.Finishes(run))
                {
                    await Task.Delay(RunJournal.PollInterval, cancellationToken);
                }

                return new Dictionary<string, object?>();
            }
            catch (OperationCanceledException)
            {
                run.Cancelled();
                throw;
            }
            finally
            {
                run.Exited();
            }
        }
    }
}

internal sealed class HeldWorkflow : IDisposable
{
    private readonly List<(WorkflowBlockRegistry Registry, HeldBlockFactory Block)> registered = [];
    private readonly List<Task> triggers = [];
    private readonly Dictionary<IServiceProvider, HttpClient> clients = [];
    private readonly ClusterAcceptanceFactory factory;

    private HeldWorkflow(ClusterAcceptanceFactory factory, string blockTypeId, RunJournal journal)
    {
        this.factory = factory;
        BlockTypeId = blockTypeId;
        Journal = journal;
    }

    public string BlockTypeId { get; }

    public RunJournal Journal { get; }

    public Guid WorkflowId { get; private set; }

    private string Definition { get; set; } = string.Empty;

    private string Mode { get; set; } = "Single";

    public static async Task<HeldWorkflow> CreateAsync(
        ClusterAcceptanceFactory factory, string mode = "Single", int maxConcurrentRuns = 1)
    {
        var held = new HeldWorkflow(factory, $"acceptance.held.{Guid.NewGuid():N}", new RunJournal());
        foreach (var host in factory.Hosts)
        {
            var block = new HeldBlockFactory(host, held.BlockTypeId, held.Journal);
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

    public async Task<HttpResponseMessage> SetLimitAsync(int maxConcurrentRuns)
    {
        using var client = factory.CreateClient();
        return await client.PutAsJsonAsync($"api/workflows/{WorkflowId}", new UpdateWorkflowRequest(
            $"Held {Mode}", null, SeededWorkflow.WellFormed(Definition), null, null, Mode: Mode, MaxConcurrentRuns: maxConcurrentRuns));
    }

    public Task TriggerOn(IServiceProvider host)
    {
        lock (triggers)
        {
            var run = ExecuteAsync(ClientOf(host));
            triggers.Add(run);
            return run;
        }
    }

    private HttpClient ClientOf(IServiceProvider host)
    {
        if (!clients.TryGetValue(host, out var client))
        {
            client = factory.ReplicaOf(host) is { } replica ? replica.CreateUnboundedClient() : factory.CreateClient();
            client.Timeout = Timeout.InfiniteTimeSpan;
            clients[host] = client;
        }

        return client;
    }

    private async Task ExecuteAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync($"api/workflows/{WorkflowId}/execute", new { });
        response.EnsureSuccessStatusCode();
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

        foreach (var client in clients.Values)
        {
            client.Dispose();
        }
    }
}
