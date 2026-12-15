using System.Collections.Immutable;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledBlockScriptRunTests
{
    private static readonly TimeSpan HangGuard = PooledBlockRig.HangGuard;

    [Fact]
    public async Task A_script_host_call_from_an_executing_block_runs_as_the_run_owner_in_the_run()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        rig.GrantedPermissions = [PluginPermissions.WorkflowsScriptHost];
        rig.Scopes.OnExecute = async (_, context, _) =>
        {
            var binding = Guid.ParseExact(context.Meta[PoolRequestMeta.Binding], "N");
            var subject = rig.Scopes.Opened.Last().SubjectId;
            await rig.Scopes.Pool.CallHostAsync(
                ScriptHostTargets.HomeGet,
                JsonSerializer.SerializeToElement(new ScriptSubjectRequest(subject), PoolScriptJson.Default.ScriptSubjectRequest),
                BindingMeta.Of(binding));
            return PooledWorkflowBlockPluginTests.Outputs();
        };
        var factory = rig.Factory();
        await using var run = rig.NewRun();
        var context = await rig.ContextAsync(factory, run);

        await factory.Create().ExecuteAsync(PooledWorkflowBlockPluginTests.Inputs(("Text", "hello")), context, CancellationToken.None).WaitAsync(HangGuard);

        rig.Scopes.ScriptHosts.Created.Should().Equal((context.UserId, context.ExecutionId));
    }

    [Fact]
    public async Task The_execute_request_carries_the_host_clock()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        rig.Clock.UtcNow = new DateTimeOffset(2026, 7, 4, 9, 30, 0, TimeSpan.Zero);
        var factory = rig.Factory();
        await using var run = rig.NewRun();

        await PooledWorkflowBlockPluginTests.ExecuteAsync(rig, factory, run);

        rig.Scopes.Executed.Single().HostTime.Should().Be(rig.Clock.UtcNow);
    }

    [Fact]
    public async Task A_block_in_a_run_a_script_started_is_refused_when_every_block_place_of_its_type_is_taken()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var release = new TaskCompletionSource<BlockExecuteResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scopes.OnExecute = (_, _, _) => release.Task;
        var factory = rig.Factory();
        await using var run = rig.NewRun();
        var held = Enumerable.Range(0, PoolCallLimits.MaxOutstandingPerOwner)
            .Select(_ => PooledWorkflowBlockPluginTests.ExecuteAsync(rig, factory, run))
            .ToList();
        await rig.Scopes.WaitForExecutedAsync(PoolCallLimits.MaxOutstandingPerOwner).WaitAsync(HangGuard);
        await using var nestedRun = rig.NewRun();

        var failure = await ScriptHostServices.WithTriggerChainAsync(
            ImmutableStack<Guid>.Empty.Push(Guid.NewGuid()),
            () => PooledWorkflowBlockPluginTests.FailureAsync(() => PooledWorkflowBlockPluginTests.ExecuteAsync(rig, factory, nestedRun)));
        release.SetResult(PooledWorkflowBlockPluginTests.Outputs());
        await Task.WhenAll(held).WaitAsync(HangGuard);

        failure.Should().BeOfType<PooledBlockCodedException>().Which.Code.Should().Be(PooledBlockCodes.NestedPlacesTaken);
        rig.Scopes.Executed.Should().HaveCount(PoolCallLimits.MaxOutstandingPerOwner);
    }

    [Fact]
    public async Task A_block_outside_a_script_chain_waits_for_a_place_and_runs()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var release = new TaskCompletionSource<BlockExecuteResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scopes.OnExecute = (_, _, _) => release.Task;
        var factory = rig.Factory();
        await using var run = rig.NewRun();
        var held = Enumerable.Range(0, PoolCallLimits.MaxOutstandingPerOwner)
            .Select(_ => PooledWorkflowBlockPluginTests.ExecuteAsync(rig, factory, run))
            .ToList();
        await rig.Scopes.WaitForExecutedAsync(PoolCallLimits.MaxOutstandingPerOwner).WaitAsync(HangGuard);

        var waiting = PooledWorkflowBlockPluginTests.ExecuteAsync(rig, factory, run);
        release.SetResult(PooledWorkflowBlockPluginTests.Outputs());

        await Task.WhenAll([.. held, waiting]).WaitAsync(HangGuard);
        rig.Scopes.Executed.Should().HaveCount(PoolCallLimits.MaxOutstandingPerOwner + 1);
    }
}
