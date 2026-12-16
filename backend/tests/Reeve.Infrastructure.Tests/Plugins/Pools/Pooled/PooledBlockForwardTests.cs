using System.Collections.Immutable;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledBlockForwardTests
{
    private const string Pool = "garage";

    private static readonly TimeSpan HangGuard = PooledBlockRig.HangGuard;

    private static async Task<(PooledBlockRig Rig, RecordingPoolTypeForward Forward)> StartAsync(bool hostKnown = true, string? held = Pool)
    {
        var forward = new RecordingPoolTypeForward();
        forward.AnswersWith(PooledWorkflowBlockPluginTests.Outputs(("Result", "from-host"), ("Count", 3)));
        var remote = hostKnown ? BlockForwardingDoubles.HostedBy(Pool) : new Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward.FakeRemotePlugins();
        var rig = await PooledBlockRig.StartAsync(forwarding: BlockForwardingDoubles.Over(new FixedHeldPool(held), remote, forward));
        return (rig, forward);
    }

    private static Task<IReadOnlyDictionary<string, object?>> RunAsync(PooledBlockRig rig, CancellationToken cancellationToken = default) =>
        Run(rig, cancellationToken);

    private static async Task<IReadOnlyDictionary<string, object?>> Run(PooledBlockRig rig, CancellationToken cancellationToken)
    {
        var factory = rig.Factory();
        await using var run = rig.NewRun();
        return await PooledWorkflowBlockPluginTests.ExecuteAsync(rig, factory, run, cancellationToken: cancellationToken);
    }

    private static async Task<Exception> FailedAsync(PooledBlockRig rig) =>
        await PooledWorkflowBlockPluginTests.FailureAsync(() => Run(rig, CancellationToken.None));

    [Fact]
    public async Task A_block_of_a_type_whose_pool_another_backend_hosts_is_forwarded_whole_to_that_host_and_runs_in_no_local_scope()
    {
        var (rig, forward) = await StartAsync();
        await using var _ = rig;

        var outputs = await RunAsync(rig);

        var sent = forward.Sent.Should().ContainSingle().Which;
        sent.Operation.Should().Be(PoolTypeForwardOperations.BlockExecute);
        sent.Destination.Should().Be(new PoolTypeForwardDestination(BlockForwardingDoubles.Host, Pool, BlockForwardingDoubles.PoolReplica, ScopeRig.TypeId));
        var request = sent.Body.Deserialize(PoolPluginJson.Default.BlockExecuteRequest)!;
        request.BlockTypeId.Should().Be(PooledBlockRig.EchoId);
        request.Inputs["Text"].GetString().Should().Be("hello");
        sent.CallId.Should().NotBeNull().And.NotBe(Guid.Empty);
        ((JsonElement)outputs["Result"]!).GetString().Should().Be("from-host");
        rig.Scopes.Opened.Should().BeEmpty();
        rig.Scopes.Executed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_forwarded_execute_carries_the_run_s_owner_its_execution_and_the_trigger_chain_it_runs_on()
    {
        var (rig, forward) = await StartAsync();
        await using var _ = rig;
        var factory = rig.Factory();
        await using var run = rig.NewRun();
        var context = await rig.ContextAsync(factory, run);
        var outer = Guid.NewGuid();
        var inner = Guid.NewGuid();

        await ScriptHostServices.WithTriggerChainAsync(
            ImmutableStack<Guid>.Empty.Push(outer).Push(inner),
            () => factory.Create().ExecuteAsync(PooledWorkflowBlockPluginTests.Inputs(("Text", "hello")), context, CancellationToken.None).WaitAsync(HangGuard));

        var carried = forward.Sent.Single().Run!;
        (carried.OwnerUserId, carried.ExecutionId).Should().Be((context.UserId, context.ExecutionId));
        carried.TriggerChain.Should().Equal(inner, outer);
    }

    [Fact]
    public async Task A_forwarded_execute_outside_a_script_chain_carries_an_empty_chain()
    {
        var (rig, forward) = await StartAsync();
        await using var _ = rig;

        await RunAsync(rig);

        forward.Sent.Single().Run!.TriggerChain.Should().BeEmpty();
    }

    [Fact]
    public async Task A_forwarded_execute_carries_the_host_clock()
    {
        var (rig, forward) = await StartAsync();
        await using var _ = rig;
        rig.Clock.UtcNow = new DateTimeOffset(2026, 7, 4, 9, 30, 0, TimeSpan.Zero);

        await RunAsync(rig);

        forward.Sent.Single().Body.Deserialize(PoolPluginJson.Default.BlockExecuteRequest)!.HostTime.Should().Be(rig.Clock.UtcNow);
    }

    [Fact]
    public async Task A_forwarded_execute_carries_a_finite_deadline_and_a_local_execute_carries_none()
    {
        var (rig, forward) = await StartAsync();
        await using var _ = rig;
        await RunAsync(rig);

        forward.Sent.Single().Deadline.Should().BePositive();
        await using var local = await PooledBlockRig.StartAsync();
        await RunAsync(local);
        local.Scopes.Calls.CountOf(Reeve.PluginHost.Protocol.Plugins.BlockTargets.Execute).Should().Be(1);
    }

    [Fact]
    public async Task A_pool_the_rule_holds_with_no_known_host_runs_the_local_path_and_its_refusal()
    {
        var (rig, forward) = await StartAsync(hostKnown: false);
        await using var _ = rig;

        await RunAsync(rig);

        forward.Sent.Should().BeEmpty();
        rig.Scopes.Opened.Should().ContainSingle();
    }

    [Fact]
    public async Task A_type_the_rule_does_not_hold_runs_in_a_local_scope()
    {
        var (rig, forward) = await StartAsync(held: null);
        await using var _ = rig;

        await RunAsync(rig);

        forward.Sent.Should().BeEmpty();
        rig.Scopes.Opened.Should().ContainSingle();
    }

    [Theory]
    [InlineData(PoolForwardCodes.NotHost, PooledBlockCodes.ForwardNotHost)]
    [InlineData(PoolForwardCodes.HostFenced, PooledBlockCodes.ForwardHostFenced)]
    [InlineData(PoolForwardCodes.BuildMismatch, PooledBlockCodes.ForwardBuildMismatch)]
    [InlineData(PoolForwardCodes.NotTaken, PooledBlockCodes.ForwardNotTaken)]
    [InlineData(PoolForwardCodes.Refused, PooledBlockCodes.ForwardRefused)]
    [InlineData(PoolForwardCodes.Failed, PooledBlockCodes.ForwardFailed)]
    [InlineData(PoolTypeForwardCodes.RequestTooLarge, PooledBlockCodes.InputTooLarge)]
    [InlineData(PoolTypeForwardCodes.ResponseTooLarge, PooledBlockCodes.OutputTooLarge)]
    [InlineData(PooledBlockCodes.NestedPlacesTaken, PooledBlockCodes.NestedPlacesTaken)]
    public async Task Each_forward_failure_ends_the_block_as_its_own_coded_error_and_is_not_retried(string forwardCode, string blockCode)
    {
        var (rig, forward) = await StartAsync();
        await using var _ = rig;
        forward.Fails(new PooledPluginCallException(forwardCode, "the relay said so"));

        var failure = await FailedAsync(rig);

        var coded = failure.Should().BeOfType<PooledBlockCodedException>().Which;
        coded.Code.Should().Be(blockCode);
        coded.Message.Should().Contain("the relay said so");
        forward.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task The_end_of_the_budget_or_an_unconfirmed_forward_ends_the_block_as_a_forward_timeout_that_may_have_run()
    {
        var (rig, forward) = await StartAsync();
        await using var _ = rig;
        forward.Fails(new TimeoutException("forward unconfirmed"));

        var failure = await FailedAsync(rig);

        var coded = failure.Should().BeOfType<PooledBlockCodedException>().Which;
        coded.Code.Should().Be(PooledBlockCodes.ForwardTimeout);
        coded.Message.Should().Contain("may have run");
        forward.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task A_failed_answer_of_the_block_keeps_its_workflow_code_after_the_host_and_the_relay()
    {
        var (rig, forward) = await StartAsync();
        await using var _ = rig;
        forward.Fails(new PooledPluginCallException(
            BlockFaults.Failed, "it threw", new Dictionary<string, string> { [BlockFaults.KindKey] = BlockFaults.KindCoded, [BlockFaults.WorkflowCodeKey] = "vendor-code" }));

        var failure = await FailedAsync(rig);

        failure.Should().BeOfType<PooledBlockCodedException>().Which.Code.Should().Be("vendor-code");
    }

    [Fact]
    public async Task A_failed_answer_of_an_http_block_fault_stays_an_http_request_failure()
    {
        var (rig, forward) = await StartAsync();
        await using var _ = rig;
        forward.Fails(new PooledPluginCallException(
            BlockFaults.Failed, "unreachable", new Dictionary<string, string> { [BlockFaults.KindKey] = BlockFaults.KindHttp }));

        var failure = await FailedAsync(rig);

        failure.Should().BeOfType<HttpRequestException>();
    }

    [Fact]
    public async Task A_cancellation_by_the_engine_reaches_the_forward_and_is_not_mapped_to_a_block_error()
    {
        var (rig, forward) = await StartAsync();
        await using var _ = rig;
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        forward.Answer = async (_, _, _, _, _, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return default;
        };

        var running = RunAsync(rig, cancellation.Token);
        await started.Task.WaitAsync(HangGuard);
        await cancellation.CancelAsync();

        await running.Awaiting(r => r.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
        forward.LastToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task An_output_that_does_not_read_as_its_port_type_fails_at_the_forwarder_as_the_local_execute_does()
    {
        var (rig, forward) = await StartAsync();
        await using var _ = rig;
        forward.AnswersWith(PooledWorkflowBlockPluginTests.Outputs(("Count", "not a number")));
        var factory = rig.Factory();
        var types = await PooledBlockRig.TypesOf(factory);
        await using var run = rig.NewRun();

        var failure = await PooledWorkflowBlockPluginTests.FailureAsync(
            () => PooledWorkflowBlockPluginTests.ExecuteAsync(rig, factory, run, types: types));

        failure.Should().BeOfType<PooledBlockCodedException>().Which.Code.Should().Be(PooledBlockCodes.OutputTypeMismatch);
    }

    [Fact]
    public async Task An_answer_of_the_host_that_does_not_read_as_a_block_response_fails_with_the_forward_failed_code_and_says_the_block_may_have_run()
    {
        var (rig, forward) = await StartAsync();
        await using var _ = rig;
        forward.Answer = (_, _, _, _, _, _) => Task.FromResult(JsonSerializer.SerializeToElement("not a block response"));

        var failure = await FailedAsync(rig);

        var coded = failure.Should().BeOfType<PooledBlockCodedException>().Which;
        coded.Code.Should().Be(PooledBlockCodes.ForwardFailed);
        coded.Message.Should().Contain("may have run");
    }
}
