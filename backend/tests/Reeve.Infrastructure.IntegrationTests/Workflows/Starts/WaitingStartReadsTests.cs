using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orleans;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Starts;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workflows.Starts;

public enum CallOrder
{
    RunReachesTheRunFirst,
    SettledReachesTheRunFirst,
    TheRunEndsBeforeAnybodyAsks,
}

internal sealed class RunCallGates : IOutgoingGrainCallFilter
{
    public Func<Guid, Task>? BeforeSettled { get; set; }

    public Func<Guid, Task>? BeforeRun { get; set; }

    public bool LosesRun { get; set; }

    public async Task Invoke(IOutgoingGrainCallContext context)
    {
        if (context.InterfaceMethod.DeclaringType == typeof(IWorkflowRunGrain))
        {
            var executionId = context.TargetId.GetGuidKey();
            switch (context.InterfaceMethod.Name)
            {
                case nameof(IWorkflowRunGrain.Run) when LosesRun:
                    return;
                case nameof(IWorkflowRunGrain.Run) when BeforeRun is { } gate:
                    await gate(executionId);
                    break;
                case nameof(IWorkflowRunGrain.Settled) when BeforeSettled is { } gate:
                    await gate(executionId);
                    break;
            }
        }

        await context.Invoke();
    }
}

[Collection("InfrastructureIntegration")]
public sealed class WaitingStartReadsTests : IAsyncDisposable
{
    private const string Probe = ProbeLeafBlock.TypeId;

    private static readonly (string, string)[] OneProbe = [("a", Probe)];

    private readonly RunCallGates gates = new();

    private WorkflowRunWorld world = null!;

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Theory]
    [InlineData(1, CallOrder.RunReachesTheRunFirst)]
    [InlineData(1, CallOrder.SettledReachesTheRunFirst)]
    [InlineData(1, CallOrder.TheRunEndsBeforeAnybodyAsks)]
    [InlineData(3, CallOrder.RunReachesTheRunFirst)]
    [InlineData(3, CallOrder.SettledReachesTheRunFirst)]
    [InlineData(3, CallOrder.TheRunEndsBeforeAnybodyAsks)]
    public async Task A_start_that_waits_reads_no_run_and_writes_as_much_as_one_that_does_not(int blocks, CallOrder order)
    {
        var nodes = Enumerable.Range(1, blocks).Select(index => ($"n{index}", Probe)).ToArray();
        await StartWorldAsync(nodes);
        await StartWithoutWaitingAsync();
        using var statements = new DatabaseStatements(DatabaseName);
        var alone = await StartWithoutWaitingAsync();
        var unwaited = CostOf(statements);
        Arrange(order);

        var completed = (await CallAsync()).Should().BeOfType<WorkflowCallResult.Completed>().Which;
        await world.Arrivals.ReleaseHandledAsync(completed.ExecutionId);

        CostOf(statements).Should().Be(unwaited with { Reads = 0 });
        ToldOf(completed.ExecutionId).Should().Equal(ToldOf(alone));
        nodes.Should().OnlyContain(node => world.Board.CountOf(node.Item1) == 3);
    }

    [Theory]
    [InlineData(100, 0)]
    [InlineData(200_000, 1)]
    public async Task The_outputs_come_with_the_answer_and_large_ones_from_the_stored_run(int length, int reads)
    {
        await StartWorldAsync(OneProbe);
        var text = new string(new Random(1).GetItems<char>("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", length));
        await world.RewriteDefinitionAsync(
            world.WorkflowId,
            MachineGraphs.Chain(
                new GraphStep("a", Probe),
                new GraphStep("b", Probe),
                new GraphStep("out", WorkflowGraphHelpers.WorkflowOutputBlockTypeId)
                {
                    Wires = new Dictionary<string, (string, string)> { ["Text"] = ("a", "Text") },
                }),
            """[{"name":"Text","type":"String"}]""");
        world.Board.Text = text;
        using var statements = new DatabaseStatements(DatabaseName);

        var result = await CallOnOtherSiloAsync();

        result.Should().BeOfType<WorkflowCallResult.Completed>().Which.Outputs.Should().Equal(
            new Dictionary<string, object?> { ["Text"] = text });
        ReadsOf(statements).Should().HaveCount(reads);
    }

    [Theory]
    [InlineData(CallOrder.RunReachesTheRunFirst)]
    [InlineData(CallOrder.SettledReachesTheRunFirst)]
    [InlineData(CallOrder.TheRunEndsBeforeAnybodyAsks)]
    public async Task A_run_that_fails_answers_its_failure_without_a_read(CallOrder order)
    {
        await StartWorldAsync(OneProbe);
        world.Board.Fail("a");
        Arrange(order);
        using var statements = new DatabaseStatements(DatabaseName);

        var result = await CallAsync();

        result.Should().BeOfType<WorkflowCallResult.Failed>().Which.Failure.NodeId.Should().Be("a");
        ReadsOf(statements).Should().BeEmpty();
    }

    [Theory]
    [InlineData(CallOrder.RunReachesTheRunFirst)]
    [InlineData(CallOrder.SettledReachesTheRunFirst)]
    public async Task A_run_that_parks_answers_parked_without_a_read(CallOrder order)
    {
        await StartWorldAsync([("w", WaitBlock.DefaultTypeId)]);
        world.Waits.Trigger("w", ["k"]);
        Arrange(order);
        using var statements = new DatabaseStatements(DatabaseName);

        var result = await CallAsync();

        result.Should().BeOfType<WorkflowCallResult.Parked>();
        ReadsOf(statements).Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_that_parked_before_anybody_asked_answers_parked()
    {
        await StartWorldAsync([("w", WaitBlock.DefaultTypeId)]);
        world.Waits.Trigger("w", ["k"]);
        gates.BeforeSettled = world.ParkedAsync;

        var result = await CallAsync();

        result.Should().BeOfType<WorkflowCallResult.Parked>();
    }

    [Fact]
    public async Task A_cancel_that_reaches_the_run_ahead_of_its_run_message_ends_it_before_its_first_block()
    {
        await StartWorldAsync(OneProbe);
        gates.BeforeRun = async executionId =>
        {
            await world.Arrivals.OfAsync(executionId);
            await world.Grain(world.Cluster.Silos[1], executionId).Cancel();
        };
        using var statements = new DatabaseStatements(DatabaseName);

        var result = await CallAsync();

        result.Should().BeOfType<WorkflowCallResult.Cancelled>();
        world.Board.CountOf("a").Should().Be(0);
        ReadsOf(statements).Should().BeEmpty();
    }

    [Fact]
    public async Task A_queued_run_that_gets_its_place_answers_without_a_read_of_the_ended_run()
    {
        await StartWorldAsync(OneProbe);
        await world.ConfigureWorkflowAsync(world.WorkflowId, WorkflowMode.Queued, maxConcurrentRuns: 1);
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        var first = CallAsync();
        await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
        gates.BeforeSettled = world.Arrivals.ReleaseHandledAsync;
        using var statements = new DatabaseStatements(DatabaseName);
        var second = CallAsync();
        await Reeve.Infrastructure.Tests.Plugins.Spin.UntilAsync(
            () => Task.FromResult(ReadsOf(statements).Count > 0), WorkflowRunWorld.Generous, "nobody asked for the place of the queued run");

        hold.Release();

        (await first).Should().BeOfType<WorkflowCallResult.Completed>();
        (await second).Should().BeOfType<WorkflowCallResult.Completed>();
        ReadsOf(statements).Should().BeEmpty();
        world.Board.CountOf("a").Should().Be(2);
    }

    [Fact]
    public async Task A_run_whose_ended_activation_is_lost_before_anybody_asked_is_read_once()
    {
        await StartWorldAsync(OneProbe);
        gates.BeforeSettled = async executionId =>
        {
            await world.Arrivals.ReleaseHandledAsync(executionId);
            await world.DeactivateAsync(world.Cluster.Silos[0], executionId);
        };
        using var statements = new DatabaseStatements(DatabaseName);

        var result = await CallAsync();

        result.Should().BeOfType<WorkflowCallResult.Completed>();
        CostOf(statements).Should().Be(new RunCost(Reads: 1, Writes: 5));
    }

    [Fact]
    public async Task A_run_whose_run_message_is_lost_is_opened_from_its_row_for_the_caller_that_waits()
    {
        await StartWorldAsync(OneProbe);
        gates.LosesRun = true;
        using var statements = new DatabaseStatements(DatabaseName);

        var result = await CallAsync();

        result.Should().BeOfType<WorkflowCallResult.Completed>();
        ReadsOf(statements).Should().ContainSingle();
    }

    [Fact]
    public async Task A_run_message_that_comes_after_the_run_was_opened_from_its_row_runs_no_block_again()
    {
        await StartWorldAsync(OneProbe, options => options.RunPatience = TimeSpan.FromMilliseconds(50));
        var hold = world.Board.HoldFirst("a", honorsCancellation: false);
        var told = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        gates.BeforeRun = async executionId =>
        {
            await hold.Entered.WaitAsync(WorkflowRunWorld.Generous);
            told.TrySetResult(executionId);
        };

        var call = CallAsync();
        await world.Arrivals.RunToldAsync(await told.Task.WaitAsync(WorkflowRunWorld.Generous));
        hold.Release();

        (await call).Should().BeOfType<WorkflowCallResult.Completed>();
        world.Board.CountOf("a").Should().Be(1);
    }

    [Fact]
    public async Task A_replica_that_stops_before_the_run_message_came_fails_the_caller_and_the_run_goes_on_elsewhere()
    {
        await StartWorldAsync(OneProbe, options => options.RunPatience = TimeSpan.FromHours(1));
        await StartWithoutWaitingAsync();
        var leaving = world.Cluster.Silos[1];
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gates.BeforeRun = async executionId =>
        {
            gates.BeforeRun = null;
            await world.Arrivals.OfAsync(executionId);
            await Task.Run(() => world.Cluster.StopAsync(leaving));
            stopped.TrySetResult();
        };

        var call = () => CallOnOtherSiloAsync();

        var lost = (await call.Should().ThrowAsync<WorkflowOutcomeLostException>()).Which;
        lost.InnerException.Should().BeOfType<WorkflowWaitSiloStoppingException>();
        await stopped.Task.WaitAsync(WorkflowRunWorld.Generous);
        await world.Grain(world.Cluster.Silos[0], lost.ExecutionId).Run();
        await world.Arrivals.ReleaseHandledAsync(lost.ExecutionId);
        world.Board.CountOf("a").Should().Be(2);
    }

    [Fact]
    public async Task An_ended_run_nobody_asks_about_leaves_memory_after_a_while()
    {
        await StartWorldAsync(OneProbe, options => options.EndedHold = TimeSpan.FromMilliseconds(50));

        var id = await StartWithoutWaitingAsync(awaited: true);

        await Reeve.Infrastructure.Tests.Plugins.Spin.UntilAsync(
            async () => !await world.IsActiveAsync(id), WorkflowRunWorld.Generous, "the ended run stayed active");
    }

    private string DatabaseName => new NpgsqlConnectionStringBuilder(world.Cluster.ConnectionString).Database!;

    private IEnumerable<string> ToldOf(Guid executionId) =>
        world.Live.Told.Where(told => told.ExecutionId == executionId).Select(told => told.Said);

    private static bool IsRead(string statement) => statement.TrimStart().StartsWith("SELECT", StringComparison.Ordinal);

    private static bool ReadsOneRun(string statement) =>
        IsRead(statement)
        && statement.Contains("machine_runs", StringComparison.Ordinal)
        && statement.Contains("execution_id = @", StringComparison.Ordinal);

    private static List<string> ReadsOf(DatabaseStatements statements) => [.. statements.Taken().Where(ReadsOneRun)];

    private static RunCost CostOf(DatabaseStatements statements)
    {
        var taken = statements.Taken();
        return new RunCost(
            taken.Count(ReadsOneRun),
            taken.Count(statement => WorkflowStartsTests.DrivesARun(statement) && !IsRead(statement)));
    }

    private void Arrange(CallOrder order)
    {
        gates.BeforeSettled = order switch
        {
            CallOrder.RunReachesTheRunFirst => world.Arrivals.RunToldAsync,
            CallOrder.TheRunEndsBeforeAnybodyAsks => world.Arrivals.ReleaseHandledAsync,
            _ => null,
        };
        gates.BeforeRun = order == CallOrder.SettledReachesTheRunFirst ? world.Arrivals.OfAsync : null;
    }

    private async Task StartWorldAsync((string, string)[] nodes, Action<WorkflowRunGrainOptions>? options = null)
    {
        world = await WorkflowRunWorld.StartAsync(2, nodes, new WorkflowRunWorldSettings
        {
            StoredPrograms = true,
            RealWorkflowGrain = true,
            RetryInterval = TimeSpan.FromHours(1),
            OutgoingCalls = gates,
            RunGrain = options,
        });
        world.Permissions.Shared = true;
    }

    private async Task<Guid> StartWithoutWaitingAsync(bool awaited = false)
    {
        var result = await world.FrontDoor(world.Cluster.Silos[0])
            .StartAsync(new WorkflowStartCommand(world.WorkflowId) { Awaited = awaited }, CancellationToken.None);
        var id = result.Should().BeOfType<WorkflowStartResult.Started>().Which.ExecutionId;
        await world.Arrivals.ReleaseHandledAsync(id);
        return id;
    }

    private Task<WorkflowCallResult> CallAsync() =>
        world.FrontDoorServices(world.Cluster.Silos[0]).GetRequiredService<IWorkflowCalls>()
            .CallAsync(new WorkflowCall(new WorkflowStartCommand(world.WorkflowId)), CancellationToken.None)
            .WaitAsync(WorkflowRunWorld.Generous);

    private Task<WorkflowCallResult> CallOnOtherSiloAsync()
    {
        RequestContext.Set(IPlacementDirector.PlacementHintKey, world.Cluster.Silos[1].Address);
        try
        {
            return CallAsync();
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }
    }

    private sealed record RunCost(int Reads, int Writes);
}
