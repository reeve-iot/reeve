using System.Collections.Immutable;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class ForwardedBlockExecutionTests
{
    private static readonly TimeSpan HangGuard = PooledBlockRig.HangGuard;

    private static ForwardedBlockExecution Operation(PooledBlockRig rig, bool known = true) =>
        new(rig.ScopeFactory, typeId => known && typeId == ScopeRig.TypeId ? rig.Owner : null, Substitute.For<Reeve.Application.Abstractions.IReplicaRequestRelay>(), NullLoggerFactory.Instance, new KnownSecretRegistry());

    private static PoolTypeForwardRequest Request(string blockTypeId = PooledBlockRig.EchoId, PoolTypeForwardRun? run = null) =>
        new(
            Reeve.PluginHost.Protocol.PoolBuild.Current, "garage", Guid.NewGuid(), ScopeRig.TypeId, PoolTypeForwardOperations.BlockExecute,
            JsonSerializer.SerializeToElement(
                new BlockExecuteRequest(
                    blockTypeId, new Dictionary<string, JsonElement> { ["Text"] = JsonSerializer.SerializeToElement("hello") }, "n", Guid.NewGuid(), Guid.NewGuid(), ["Result"], null, new Dictionary<string, string> { ["Text"] = "String?" }, DateTimeOffset.UnixEpoch),
                PoolPluginJson.Default.BlockExecuteRequest),
            300_000,
            Run: run ?? Run());

    private static PoolTypeForwardRun Run(params Guid[] chain) => new(Guid.NewGuid(), Guid.NewGuid(), chain);

    private static void ExecuteCallsTheScriptHost(PooledBlockRig rig, string target, Func<Guid, JsonElement> request)
    {
        rig.GrantedPermissions = [PluginPermissions.WorkflowsScriptHost];
        rig.Scopes.OnExecute = async (_, context, _) =>
        {
            var binding = Guid.ParseExact(context.Meta[PoolRequestMeta.Binding], "N");
            var subject = rig.Scopes.Opened.Last().SubjectId;
            await rig.Scopes.Pool.CallHostAsync(target, request(subject), BindingMeta.Of(binding));
            return PooledWorkflowBlockPluginTests.Outputs();
        };
    }

    private static async Task AssertEverythingClosedAsync(PooledBlockRig rig, int builds)
    {
        await rig.Scopes.WaitForClosedAsync(builds).WaitAsync(HangGuard);
        rig.Facades.Should().HaveCount(builds);
        foreach (var facade in rig.Facades)
        {
            await ((IAsyncDisposable)facade).Received(1).DisposeAsync();
        }
    }

    [Fact]
    public async Task A_forwarded_execute_runs_the_block_in_a_type_scope_the_host_opens_and_answers_its_outputs()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        rig.Scopes.OnExecute = (_, _, _) => Task.FromResult(PooledWorkflowBlockPluginTests.Outputs(("Result", "echoed")));

        var answer = await Operation(rig).RunAsync(Request(), CancellationToken.None).WaitAsync(HangGuard);

        answer.Deserialize(PoolPluginJson.Default.BlockExecuteResponse)!.Outputs["Result"].GetString().Should().Be("echoed");
        var executed = rig.Scopes.Executed.Should().ContainSingle().Which;
        executed.BlockTypeId.Should().Be(PooledBlockRig.EchoId);
        executed.Inputs["Text"].GetString().Should().Be("hello");
        executed.InputTypes.Should().Equal(new Dictionary<string, string> { ["Text"] = "String?" });
        rig.Scopes.Opened.Single().SubjectId.Should().Be(Reeve.Infrastructure.Plugins.PluginExtensionGrantScope.DeriveInstanceId(ScopeRig.TypeId));
    }

    [Fact]
    public async Task A_script_host_call_of_a_forwarded_execute_runs_as_the_carried_owner_in_the_carried_execution()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        ExecuteCallsTheScriptHost(
            rig,
            ScriptHostTargets.HomeGet,
            subject => JsonSerializer.SerializeToElement(new ScriptSubjectRequest(subject), PoolScriptJson.Default.ScriptSubjectRequest));
        var run = Run();

        await Operation(rig).RunAsync(Request(run: run), CancellationToken.None).WaitAsync(HangGuard);

        rig.Scopes.ScriptHosts.Created.Should().Equal((run.OwnerUserId, run.ExecutionId));
    }

    [Fact]
    public async Task A_workflow_a_forwarded_execute_s_script_triggers_starts_here_on_the_carried_trigger_chain()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var target = Guid.NewGuid();
        ImmutableStack<Guid>? seen = null;
        rig.Scopes.ScriptHosts.Host.TriggerWorkflowAsync(target, Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                seen = ScriptHostServices.CurrentTriggerChain;
                return new Dictionary<string, object?>();
            });
        ExecuteCallsTheScriptHost(
            rig,
            ScriptHostTargets.WorkflowsTrigger,
            subject => JsonSerializer.SerializeToElement(new ScriptTriggerRequest(subject, target, null), PoolScriptJson.Default.ScriptTriggerRequest));
        var outer = Guid.NewGuid();
        var inner = Guid.NewGuid();
        var run = Run(inner, outer);

        await Operation(rig).RunAsync(Request(run: run), CancellationToken.None).WaitAsync(HangGuard);

        seen.Should().Equal(inner, outer);
        rig.Scopes.ScriptHosts.Created.Should().Equal((run.OwnerUserId, run.ExecutionId));
    }

    [Fact]
    public async Task A_forwarded_execute_that_names_no_run_is_refused_before_anything_is_built_or_opened()
    {
        await using var rig = await PooledBlockRig.StartAsync();

        var failure = await PooledWorkflowBlockPluginTests.FailureAsync(
            () => Operation(rig).RunAsync(Request() with { Run = null }, CancellationToken.None));

        failure.Should().BeOfType<PoolCallException>().Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        rig.HostBuilds.Should().Be(0);
        rig.Scopes.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_forwarded_execute_whose_run_names_no_trigger_chain_is_refused_before_anything_is_built_or_opened()
    {
        await using var rig = await PooledBlockRig.StartAsync();

        var failure = await PooledWorkflowBlockPluginTests.FailureAsync(
            () => Operation(rig).RunAsync(Request() with { Run = new PoolTypeForwardRun(Guid.NewGuid(), Guid.NewGuid(), null!) }, CancellationToken.None));

        failure.Should().BeOfType<PoolCallException>().Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        rig.HostBuilds.Should().Be(0);
        rig.Scopes.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_forwarded_block_of_a_run_a_script_started_is_refused_when_every_block_place_of_its_type_on_the_host_is_taken()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var release = new TaskCompletionSource<BlockExecuteResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scopes.OnExecute = (_, _, _) => release.Task;
        var operation = Operation(rig);
        var held = Enumerable.Range(0, PoolCallLimits.MaxOutstandingPerOwner)
            .Select(_ => operation.RunAsync(Request(), CancellationToken.None))
            .ToList();
        await rig.Scopes.WaitForExecutedAsync(PoolCallLimits.MaxOutstandingPerOwner).WaitAsync(HangGuard);

        var failure = await PooledWorkflowBlockPluginTests.FailureAsync(
            () => operation.RunAsync(Request(run: Run(Guid.NewGuid())), CancellationToken.None));
        release.SetResult(PooledWorkflowBlockPluginTests.Outputs());
        await Task.WhenAll(held).WaitAsync(HangGuard);

        var refused = failure.Should().BeOfType<PoolCallException>().Which;
        refused.Code.Should().Be(PooledBlockCodes.NestedPlacesTaken);
        refused.Message.Should().Contain("the replica that hosts its pool");
        rig.Scopes.Executed.Should().HaveCount(PoolCallLimits.MaxOutstandingPerOwner);
    }

    [Fact]
    public async Task A_forwarded_block_outside_a_script_chain_waits_on_the_host_for_a_place_and_runs()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var release = new TaskCompletionSource<BlockExecuteResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scopes.OnExecute = (_, _, _) => release.Task;
        var operation = Operation(rig);
        var held = Enumerable.Range(0, PoolCallLimits.MaxOutstandingPerOwner)
            .Select(_ => operation.RunAsync(Request(), CancellationToken.None))
            .ToList();
        await rig.Scopes.WaitForExecutedAsync(PoolCallLimits.MaxOutstandingPerOwner).WaitAsync(HangGuard);

        var waiting = operation.RunAsync(Request(), CancellationToken.None);
        release.SetResult(PooledWorkflowBlockPluginTests.Outputs());

        await Task.WhenAll([.. held, waiting]).WaitAsync(HangGuard);
        rig.Scopes.Executed.Should().HaveCount(PoolCallLimits.MaxOutstandingPerOwner + 1);
    }

    [Fact]
    public async Task The_scope_and_the_facade_of_a_forwarded_execute_are_closed_after_success()
    {
        await using var rig = await PooledBlockRig.StartAsync();

        await Operation(rig).RunAsync(Request(), CancellationToken.None).WaitAsync(HangGuard);

        await AssertEverythingClosedAsync(rig, 1);
    }

    [Fact]
    public async Task The_scope_and_the_facade_are_closed_after_a_failure_and_the_failure_reaches_the_caller_with_its_code_and_data()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        rig.Scopes.OnExecute = (_, _, _) => throw PooledWorkflowBlockPluginTests.BlockFailed(BlockFaults.KindCoded, "it threw", "vendor-code");

        var failure = await PooledWorkflowBlockPluginTests.FailureAsync(() => Operation(rig).RunAsync(Request(), CancellationToken.None));

        var call = failure.Should().BeOfType<PooledPluginCallException>().Which;
        call.Code.Should().Be(BlockFaults.Failed);
        call.Data[BlockFaults.WorkflowCodeKey].Should().Be("vendor-code");
        await AssertEverythingClosedAsync(rig, 1);
    }

    [Fact]
    public async Task The_scope_and_the_facade_are_closed_after_a_cancellation()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scopes.OnExecute = async (_, _, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return default!;
        };
        using var cancellation = new CancellationTokenSource();

        var running = Operation(rig).RunAsync(Request(), cancellation.Token);
        await started.Task.WaitAsync(HangGuard);
        await cancellation.CancelAsync();

        await running.Awaiting(r => r.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
        await AssertEverythingClosedAsync(rig, 1);
    }

    [Fact]
    public async Task Each_forwarded_execute_builds_its_own_facade_and_opens_its_own_scope()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var operation = Operation(rig);

        await operation.RunAsync(Request(), CancellationToken.None).WaitAsync(HangGuard);
        await operation.RunAsync(Request(), CancellationToken.None).WaitAsync(HangGuard);

        rig.HostBuilds.Should().Be(2);
        rig.Scopes.Opened.Should().HaveCount(2);
        await AssertEverythingClosedAsync(rig, 2);
    }

    [Fact]
    public async Task A_type_the_host_holds_no_parts_of_is_refused_before_anything_is_built_or_opened()
    {
        await using var rig = await PooledBlockRig.StartAsync();

        var failure = await PooledWorkflowBlockPluginTests.FailureAsync(() => Operation(rig, known: false).RunAsync(Request(), CancellationToken.None));

        failure.Should().BeOfType<PoolCallException>().Which.Code.Should().Be(BlockFaults.Unknown);
        rig.HostBuilds.Should().Be(0);
        rig.Scopes.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_body_that_is_not_a_block_execute_request_is_refused_before_anything_is_built()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var request = Request() with { Body = JsonSerializer.SerializeToElement(new { nope = 1 }) };

        var failure = await PooledWorkflowBlockPluginTests.FailureAsync(() => Operation(rig).RunAsync(request, CancellationToken.None));

        failure.Should().BeAssignableTo<JsonException>();
        rig.HostBuilds.Should().Be(0);
    }
}
