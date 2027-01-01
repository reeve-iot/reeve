using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Workflows.Waking;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;
using GraphStep = Reeve.Tests.Shared.GraphStep;
using MachineGraphs = Reeve.Tests.Shared.MachineGraphs;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunHttpCallsTests
{
    private static readonly DateTimeOffset At = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private const string CallStack = """[{"node":"call"}]""";

    private readonly Guid executionId = Guid.NewGuid();
    private readonly List<MachineRunCommit> committed = [];
    private readonly IMachineRunStore inner = Substitute.For<IMachineRunStore>();
    private readonly Queue<Func<Task<MachineRunCommitResult>>> answers = new();

    public WorkflowRunHttpCallsTests()
    {
        inner.CommitAsync(Arg.Any<MachineRunCommit>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            committed.Add(call.Arg<MachineRunCommit>());
            return answers.Count > 0 ? answers.Dequeue()() : Stored();
        });
    }

    private WorkflowRunStore Storing(WorkflowRunHttpCalls calls) =>
        new(inner, calls, new WorkflowRunWaitAttachments(
            executionId,
            new WorkflowRunWaitSources(
                new DevicePropertyWaits(
                    new FakeLiveDeviceStates(),
                    IngestViewCaching.Standalone(Substitute.For<ISystemClock>()),
                    TestMatchGate.EveryDeviceVisible,
                    NullLogger<DevicePropertyWaits>.Instance),
                new HelperValueWaits(Substitute.For<ILiveHelperValues>(), NullLogger<HelperValueWaits>.Instance)),
            _ => { }), new WorkflowRunMemory());

    private static Task<MachineRunCommitResult> Stored() =>
        Task.FromResult<MachineRunCommitResult>(new MachineRunCommitResult.Committed(null!, false));

    [Fact]
    public async Task The_pending_lines_join_the_history_of_the_next_commit_and_leave_once_it_is_stored()
    {
        var calls = Calls();
        calls.Add([Call("first"), Call("second")], iterationIndex: 3);
        var store = Storing(calls);

        await store.CommitAsync(Commit(Own("own")));
        await store.CommitAsync(Commit());

        var entries = committed[0].History!.Batch.Entries;
        entries.Select(entry => entry.Message).Should().Equal("own", "first", "second");
        var line = entries[1];
        line.ExecutionLogId.Should().Be(executionId);
        line.NodeId.Should().Be("h");
        line.BlockTypeId.Should().Be("HttpRequest");
        line.Level.Should().Be(LogEntryLevel.Info);
        line.DataJson.Should().Be("{}");
        line.IterationIndex.Should().Be(3);
        line.CallStackJson.Should().Be(CallStack);
        line.AttemptNumber.Should().Be(2);
        line.Timestamp.Should().Be(At);
        committed[1].History!.Batch.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task A_line_whose_commit_threw_is_carried_once_by_the_next_one()
    {
        var calls = Calls();
        calls.Add([Call("line")], null);
        var store = Storing(calls);
        answers.Enqueue(() => Task.FromException<MachineRunCommitResult>(new TimeoutException("database gone")));

        await store.Invoking(failing => failing.CommitAsync(Commit())).Should().ThrowAsync<TimeoutException>();
        await store.CommitAsync(Commit());
        await store.CommitAsync(Commit());

        var first = committed[0].History!.Batch.Entries.Single();
        var repeated = committed[1].History!.Batch.Entries.Single();
        repeated.Id.Should().Be(first.Id);
        repeated.Should().NotBeSameAs(first);
        committed[2].History!.Batch.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_commit_keeps_the_lines(bool placeTaken)
    {
        var calls = Calls();
        calls.Add([Call("line")], null);
        var store = Storing(calls);
        answers.Enqueue(() => Task.FromResult<MachineRunCommitResult>(
            placeTaken ? new MachineRunCommitResult.PlaceTaken(null!) : new MachineRunCommitResult.Conflict(null!)));

        await store.CommitAsync(Commit());
        await store.CommitAsync(Commit());

        committed[1].History!.Batch.Entries.Should().ContainSingle().Which.Message.Should().Be("line");
    }

    [Fact]
    public async Task A_commit_with_no_pending_line_or_no_history_passes_through_unchanged()
    {
        var calls = Calls();
        var store = Storing(calls);
        var empty = Commit();
        var bare = Commit() with { History = null };

        await store.CommitAsync(empty);
        calls.Add([Call("line")], null);
        await store.CommitAsync(bare);
        await store.CommitAsync(Commit());

        committed[0].Should().BeSameAs(empty);
        committed[1].Should().BeSameAs(bare);
        committed[2].History!.Batch.Entries.Should().ContainSingle();
    }

    [Fact]
    public async Task A_listing_is_forwarded_to_the_store_it_wraps()
    {
        var query = new MachineRunQuery();

        await Storing(Calls()).ListAsync(query);

        await inner.Received(1).ListAsync(query, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(3999, 3999)]
    [InlineData(4000, 4000)]
    [InlineData(9000, 4000)]
    public async Task A_line_longer_than_the_column_is_cut(int length, int stored)
    {
        var calls = Calls();
        calls.Add([Call(new string('a', length))], null);

        await Storing(calls).CommitAsync(Commit());

        committed[0].History!.Batch.Entries.Single().Message.Length.Should().Be(stored);
    }

    [Fact]
    public async Task A_cut_does_not_split_a_surrogate_pair()
    {
        var calls = Calls();
        calls.Add([Call(new string('a', 3999) + "\U0001F600tail")], null);

        await Storing(calls).CommitAsync(Commit());

        committed[0].History!.Batch.Entries.Single().Message.Should().Be(new string('a', 3999));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_line_of_a_leaf_carries_its_loop_index_attempt_and_call_stack_also_when_it_is_cancelled(bool cancelled)
    {
        using var stop = new CancellationTokenSource();
        var (runner, program, image, invoke) = await SecondLoopPassAsync(cancelled ? stop : null);
        await using var provider = new ServiceCollection()
            .AddSingleton<TimeProvider>(TimeProvider.System)
            .AddScoped<IWorkflowHttpCallRecorder, WorkflowHttpCallRecorder>()
            .BuildServiceProvider();
        var calls = Calls();
        var replicas = Substitute.For<IBackendReplicas>();
        replicas.Self.Returns(new ReplicaInfo("only", "build", "address", DateTimeOffset.MinValue));
        await using var host = new WorkflowRunLeafHost(
            runner, provider.GetRequiredService<IServiceScopeFactory>(),
            new WorkflowRunScripting(Substitute.For<IWorkflowRunScopeFactory>(), Substitute.For<IWorkflowBlocks>(), NullLogger<WorkflowRunScripting>.Instance),
            new WorkflowRunExecutionCount(Substitute.For<IWorkflowRunMetrics>()),
            new InterruptedRunHold(
                replicas, Substitute.For<IServiceScopeFactory>(), TimeProvider.System, TimeProvider.System, NullLogger<InterruptedRunHold>.Instance),
            calls);

        Func<Task> run = () => host.RunAsync(program, image, invoke, stop.Token);
        if (cancelled)
            await run.Should().ThrowAsync<OperationCanceledException>();
        else
            await run();
        await Storing(calls).CommitAsync(Commit());

        var line = committed[0].History!.Batch.Entries.Single();
        line.IterationIndex.Should().Be(1);
        line.AttemptNumber.Should().Be(2);
        line.CallStackJson.Should().Be(CallStack);
    }

    private static async Task<(MachineLeafRunner Runner, MachineProgram Program, RunImage Image, InvokeLeaf Invoke)> SecondLoopPassAsync(
        CancellationTokenSource? cancels)
    {
        var clock = TimeProvider.System;
        var blocks = new RegisteredWorkflowBlocks([new ForLoopBlockFactory(), new CallingBlockFactory(cancels)]);
        var options = new WorkflowGraphExecutorOptions { TimeProvider = clock };
        var compiled = MachineCompiledWorkflow.Compile(
            MachineGraphs.Chain(MachineGraphs.ForLoop("loop", 3, MachineGraphs.Body(new GraphStep("h", CallingBlockFactory.TypeId)))),
            new CatalogueBlockShapeSource(blocks), CanvasSignature.Empty);
        var linked = await compiled.LinkStartAsync(
            MachineLinkGates.AllowAll, new MachineLinkStartChecks(blocks, options, clock.GetUtcNow()), CancellationToken.None);
        var runner = new MachineLeafRunner(
            blocks, NullLoggerFactory.Instance, NullHelperResolver.Instance, options, TimeSpan.FromSeconds(5), null, compiled.Compilation);
        var program = linked.Program;
        var policy = runner.PolicyFor(program);
        var start = new MachineRunStart(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, object?>(), null, null, [], null, null);
        var image = MachineCore.Start(linked, policy, start, clock.GetUtcNow()).Image;
        var passes = 0;
        await using var services = new ServiceCollection().BuildServiceProvider();
        while (true)
        {
            var action = MachineCore.Decide(program, policy, image, clock.GetUtcNow());
            if (action is InvokeLeaf invoke)
            {
                image = MachineCore.Apply(program, policy, image, new LeafStarted(invoke.Node), clock.GetUtcNow()).Image;
                var isCall = invoke.BlockTypeId == CallingBlockFactory.TypeId;
                if (isCall && ++passes == 2)
                    return (runner, program, image, invoke);
                var answer = isCall
                    ? new LeafCompleted(new Dictionary<string, System.Text.Json.JsonElement>(), null)
                    : await runner.RunAsync(program, image, invoke, services, CancellationToken.None);
                image = MachineCore.Apply(program, policy, image, answer, clock.GetUtcNow()).Image;
                continue;
            }

            image = MachineCore.Apply(program, policy, image, ((Advance)action).Input, clock.GetUtcNow()).Image;
        }
    }

    private WorkflowRunHttpCalls Calls()
    {
        var calls = new WorkflowRunHttpCalls(executionId);
        calls.Started(new NodeStarted(At, 2, MachineNodePath.Of([new MachineNodeSegment("h", null)]), "HttpRequest", "HTTP Request", 0, false)
        {
            CallStackJson = CallStack,
        });
        return calls;
    }

    private static RecordedHttpCall Call(string message) =>
        new("h", "HttpRequest", message, "{}", LogEntryLevel.Info) { RecordedAt = At };

    private WorkflowExecutionLogEntry Own(string message) =>
        new(Guid.NewGuid(), executionId, "n", "probe", LogEntryLevel.Info, message, null, null, null, At);

    private MachineRunCommit Commit(params WorkflowExecutionLogEntry[] entries) => new(
        executionId, 1, [], new MachineRunTarget.Running(),
        new MachineRunHistory(new WorkflowHistoryBatch(executionId, null, null, null, [], entries), "{}"), At);

    private sealed class CallingBlockFactory(CancellationTokenSource? cancels) : IWorkflowBlockFactory, IWorkflowBlockPlugin
    {
        public const string TypeId = "calling";

        public string BlockTypeId => TypeId;

        public string DisplayName => "Calling";

        public string Description => "Records one HTTP call.";

        public string Category => "Test";

        public bool IsIdempotent => true;

        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

        public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema => [];

        public IWorkflowBlockPlugin Create() => this;

        public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            context.Services.GetRequiredService<IWorkflowHttpCallRecorder>()
                .Append(new RecordedHttpCall(context.NodeId!, TypeId, "called", "{}", LogEntryLevel.Info));
            if (cancels is not null)
            {
                await cancels.CancelAsync();
                cancellationToken.ThrowIfCancellationRequested();
            }

            return new Dictionary<string, object?>();
        }
    }
}
