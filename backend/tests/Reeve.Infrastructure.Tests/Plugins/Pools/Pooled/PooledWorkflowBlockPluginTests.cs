using Reeve.Infrastructure.Plugins;
using Reeve.Contracts.Devices;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed partial class PooledWorkflowBlockPluginTests
{
    private static readonly TimeSpan HangGuard = PooledBlockRig.HangGuard;

    internal static IReadOnlyDictionary<string, object?> Inputs(params (string Name, object? Value)[] items) =>
        items.ToDictionary(item => item.Name, item => item.Value);

    internal static BlockExecuteResponse Outputs(params (string Name, object? Value)[] items) =>
        new(items.ToDictionary(item => item.Name, item => JsonSerializer.SerializeToElement(item.Value)));

    internal static PoolCallException Fault(string code, string message, params (string Key, string Value)[] data) =>
        new(code, message, data.ToDictionary(item => item.Key, item => item.Value));

    internal static PoolCallException BlockFailed(string kind, string message, string? workflowCode = null, string exceptionType = "FixtureException")
    {
        var data = new Dictionary<string, string> { [BlockFaults.KindKey] = kind, [BlockFaults.ExceptionTypeKey] = exceptionType };
        if (workflowCode is not null)
        {
            data[BlockFaults.WorkflowCodeKey] = workflowCode;
        }

        return new PoolCallException(BlockFaults.Failed, message, data);
    }

    internal static async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        PooledBlockRig rig,
        PooledWorkflowBlockFactory factory,
        AsyncServiceScope run,
        IReadOnlyDictionary<string, object?>? inputs = null,
        IReadOnlyDictionary<string, ClosedPortType>? types = null,
        IWorkflowBlockSecrets? secrets = null,
        CancellationToken cancellationToken = default)
    {
        var context = await rig.ContextAsync(factory, run, types, secrets);
        return await factory.Create().ExecuteAsync(inputs ?? Inputs(("Text", "hello")), context, cancellationToken).WaitAsync(HangGuard);
    }

    internal static async Task<Exception> FailureAsync(Func<Task> execution)
    {
        try
        {
            await execution().WaitAsync(HangGuard);
        }
        catch (Exception exception) when (exception is not TimeoutException)
        {
            return exception;
        }

        throw new Xunit.Sdk.XunitException("The execution was expected to fail.");
    }

    private static TaskCompletionSource<T> Gate<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task One_run_scope_opens_one_pool_scope_per_plugin_type_and_closes_it_before_its_host_services()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        var closesStartedWhenHostWasDisposed = -1;
        await using (var run = rig.NewRun())
        {
            await ExecuteAsync(rig, factory, run);
            await ExecuteAsync(rig, factory, run);
            ((IAsyncDisposable)rig.Facades.Single()).DisposeAsync().Returns(_ =>
            {
                closesStartedWhenHostWasDisposed = rig.Scopes.Calls.CountOf(ScopeTargets.Close);
                return ValueTask.CompletedTask;
            });
        }

        await rig.Scopes.WaitForClosedAsync(1);
        rig.Scopes.Opened.Should().ContainSingle();
        closesStartedWhenHostWasDisposed.Should().Be(1);
        await ((IAsyncDisposable)rig.Facades.Single()).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task The_synchronous_end_of_a_run_scope_also_starts_the_close()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        var run = rig.NewRun();
        await ExecuteAsync(rig, factory, run);

        run.Dispose();

        await rig.Scopes.WaitForClosedAsync(1);
    }

    [Fact]
    public async Task A_scope_whose_open_finishes_after_the_run_ended_is_closed()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var release = Gate<bool>();
        rig.Scopes.OnOpen = async (_, _) => await release.Task;
        var factory = rig.Factory();
        var run = rig.NewRun();
        var execution = ExecuteAsync(rig, factory, run);
        await rig.Scopes.WaitForOpenedAsync(1);

        await run.DisposeAsync().AsTask().WaitAsync(HangGuard);
        release.SetResult(true);

        await rig.Scopes.WaitForClosedAsync(1);
        _ = await FailureAsync(() => execution);
    }

    [Fact]
    public async Task Two_first_executions_of_one_type_share_one_open()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var release = Gate<bool>();
        rig.Scopes.OnOpen = async (_, _) => await release.Task;
        var factory = rig.Factory();
        await using var run = rig.NewRun();

        var first = ExecuteAsync(rig, factory, run);
        var second = ExecuteAsync(rig, factory, run);
        await rig.Scopes.WaitForOpenedAsync(1);
        release.SetResult(true);
        await Task.WhenAll(first, second).WaitAsync(HangGuard);

        rig.Scopes.Opened.Should().ContainSingle();
    }

    [Fact]
    public async Task An_execution_cancelled_while_the_shared_open_is_parked_does_not_fail_the_other()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var release = Gate<bool>();
        rig.Scopes.OnOpen = async (_, _) => await release.Task;
        var factory = rig.Factory();
        await using var run = rig.NewRun();
        using var cancel = new CancellationTokenSource();

        var cancelled = ExecuteAsync(rig, factory, run, cancellationToken: cancel.Token);
        await rig.Scopes.WaitForOpenedAsync(1);
        var other = ExecuteAsync(rig, factory, run);
        await cancel.CancelAsync();
        (await FailureAsync(() => cancelled)).Should().BeAssignableTo<OperationCanceledException>();
        release.SetResult(true);
        await other;

        rig.Scopes.Opened.Should().ContainSingle();
        rig.Scopes.Executed.Should().ContainSingle();
    }

    [Fact]
    public async Task The_end_of_a_run_scope_does_not_wait_for_its_pool_scopes_to_close()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var releaseClose = Gate<bool>();
        rig.Scopes.OnClose = async (_, _) => await releaseClose.Task;
        var answered = Gate<bool>();
        rig.Scopes.Calls.OnAnswered(ScopeTargets.Close, () => answered.TrySetResult(true));
        var factory = rig.Factory();
        var run = rig.NewRun();
        await ExecuteAsync(rig, factory, run);

        await run.DisposeAsync().AsTask().WaitAsync(HangGuard);

        await rig.Scopes.WaitForClosedAsync(1);
        await ((IAsyncDisposable)rig.Facades.Single()).Received(1).DisposeAsync();
        answered.Task.IsCompleted.Should().BeFalse();
        releaseClose.SetResult(true);
        await answered.Task.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_failed_open_is_tried_again_at_the_next_execution()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        await using var run = rig.NewRun();
        rig.Scopes.FailOpen = true;

        var failure = await FailureAsync(() => ExecuteAsync(rig, factory, run));
        rig.Scopes.FailOpen = false;
        await ExecuteAsync(rig, factory, run);

        failure.Should().BeOfType<PooledBlockException>();
        rig.Scopes.Opened.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_ended_scope_is_replaced_at_the_next_execution()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        await using var run = rig.NewRun();
        await ExecuteAsync(rig, factory, run);

        await rig.ReplacePoolAsync(2);
        await ExecuteAsync(rig, factory, run);

        rig.Scopes.Opened.Should().HaveCount(2);
        rig.Scopes.Executed.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_scope_whose_replica_is_no_longer_published_is_replaced_at_the_next_execution()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        await using var run = rig.NewRun();
        await ExecuteAsync(rig, factory, run);

        await rig.Scopes.LosePoolAsync();
        await rig.Scopes.PassGraceAsync();
        await rig.Scopes.ConnectNewPoolAsync(2);
        await ExecuteAsync(rig, factory, run);

        rig.Scopes.Opened.Should().HaveCount(2);
        rig.Scopes.Executed.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_waiter_cancelled_while_the_open_succeeds_leaves_the_scope_in_place_and_it_closes_with_the_run()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var release = Gate<bool>();
        rig.Scopes.OnOpen = async (_, _) => await release.Task;
        var factory = rig.Factory();
        var run = rig.NewRun();
        using var cancel = new CancellationTokenSource();

        var cancelled = ExecuteAsync(rig, factory, run, cancellationToken: cancel.Token);
        await rig.Scopes.WaitForOpenedAsync(1);
        await cancel.CancelAsync();
        (await FailureAsync(() => cancelled)).Should().BeAssignableTo<OperationCanceledException>();
        release.SetResult(true);
        await ExecuteAsync(rig, factory, run);
        await run.DisposeAsync().AsTask().WaitAsync(HangGuard);

        await rig.Scopes.WaitForClosedAsync(1);
        rig.Scopes.Opened.Should().ContainSingle();
        rig.Scopes.Executed.Should().ContainSingle();
    }

    [Fact]
    public void Only_an_open_that_did_not_succeed_is_forgotten_after_a_failed_wait()
    {
        var succeeded = Task.FromResult(1);
        var faulted = Task.FromException<int>(new InvalidOperationException("open failed"));
        var cancelled = Task.FromCanceled<int>(new CancellationToken(true));
        var running = new TaskCompletionSource<int>().Task;

        WorkflowBlockFacadeScope.OpenFailed(succeeded).Should().BeFalse();
        WorkflowBlockFacadeScope.OpenFailed(faulted).Should().BeTrue();
        WorkflowBlockFacadeScope.OpenFailed(cancelled).Should().BeTrue();
        WorkflowBlockFacadeScope.OpenFailed(running).Should().BeFalse();
    }

    [Fact]
    public async Task The_scope_carries_the_block_facade_s_host_services_and_the_described_assembly()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        await using var run = rig.NewRun();

        await ExecuteAsync(rig, factory, run);

        var opened = rig.Scopes.Opened.Single();
        opened.Grant.AssemblyPath.Should().Be(FakeFileLists.EntryInBuild);
        rig.Scopes.FileLists.Asked.Should().ContainSingle().Which.Should().Be(rig.Owner.AssemblyPath);
        opened.Grant.PluginTypeId.Should().Be(rig.Owner.PluginTypeId);
        rig.Scopes.Bindings.Find(opened.BindingId, rig.Scopes.Replica.ReplicaId)!.HostServices.Should().BeSameAs(rig.Facades.Single());
    }

    [Fact]
    public async Task A_block_of_another_type_builds_its_facade_while_an_open_is_parked()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var release = Gate<bool>();
        rig.Scopes.OnOpen = async (_, _) => await release.Task;
        var factory = rig.Factory();
        var other = rig.Factory(owner: rig.Owner with { PluginTypeId = "other.type" });
        await using var run = rig.NewRun();

        var parked = ExecuteAsync(rig, factory, run);
        await rig.Scopes.WaitForOpenedAsync(1);
        var sandbox = await rig.SandboxAsync(other, run).WaitAsync(HangGuard);
        release.SetResult(true);
        await parked;

        sandbox.Should().NotBeNull();
        rig.HostBuilds.Should().Be(2);
    }

    [Fact]
    public async Task Inputs_are_written_through_the_port_types_and_configuration_as_json()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        var types = await PooledBlockRig.TypesOf(factory);
        await using var run = rig.NewRun();
        var when = new DateTimeOffset(2026, 6, 4, 10, 0, 0, TimeSpan.Zero);

        await ExecuteAsync(
            rig, factory, run, Inputs(("Text", "hi"), ("When", when), ("Items", new List<long> { 1, 2 }), ("Mode", "fast"), ("Note", null)), types: types);

        var sent = rig.Scopes.Executed.Single();
        sent.BlockTypeId.Should().Be(PooledBlockRig.EchoId);
        sent.Inputs["Text"].GetString().Should().Be("hi");
        OffsetText().IsMatch(sent.Inputs["When"].GetString()!).Should().BeTrue("a date crosses with its offset");
        DateTimeOffset.Parse(sent.Inputs["When"].GetString()!, System.Globalization.CultureInfo.InvariantCulture).Should().Be(when);
        sent.Inputs["Items"].EnumerateArray().Select(item => item.GetInt64()).Should().Equal(1, 2);
        sent.Inputs["Mode"].GetString().Should().Be("fast");
        sent.Inputs["Note"].ValueKind.Should().Be(JsonValueKind.Null);
        sent.DeclaredOutputs.Should().Equal("Result");
        sent.NodeId.Should().Be("n");
    }

    [Fact]
    public async Task Inputs_cross_with_their_port_types_and_a_device_subtype_crosses_as_a_device()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory(PooledBlockRig.Block(inputs: []) with { HasDynamicPorts = true });
        var types = await PooledBlockRig.TypesOf(factory, configuration: new Dictionary<string, string>
        {
            ["InputPorts"] = """[{"name":"Lamp","type":"LightDevice"},{"name":"Lamps","type":"Collection<LightDevice>"},{"name":"Where","type":"Room?"},{"name":"Amount","type":"Int"}]""",
        });
        await using var run = rig.NewRun();
        var lamp = Guid.NewGuid();

        await ExecuteAsync(
            rig,
            factory,
            run,
            Inputs(("Lamp", new DeviceRef(lamp)), ("Lamps", new List<DeviceRef> { new(lamp) }), ("Where", null), ("Amount", 3L), ("Mode", "fast")),
            types: types);

        var sent = rig.Scopes.Executed.Single();
        sent.InputTypes.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["Lamp"] = "Device",
            ["Lamps"] = "Collection<Device>",
            ["Where"] = "Room?",
            ["Amount"] = "Int",
        });
        sent.Inputs["Lamp"].GetString().Should().Be(lamp.ToString("D"));
        sent.Inputs["Lamps"].EnumerateArray().Select(item => item.GetString()).Should().Equal(lamp.ToString("D"));
        sent.Inputs["Where"].ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_dynamic_output_is_read_through_its_port_type()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory(PooledBlockRig.Block(inputs: [], outputs: []) with { HasDynamicPorts = true });
        var types = await PooledBlockRig.TypesOf(factory, configuration: new Dictionary<string, string>
        {
            ["OutputPorts"] = """[{"name":"Where","type":"Room"},{"name":"Lamps","type":"Collection<LightDevice>"}]""",
        });
        var room = Guid.NewGuid();
        var lamp = Guid.NewGuid();
        rig.Scopes.OnExecute = (_, _, _) => Task.FromResult(Outputs(("Where", room.ToString("D")), ("Lamps", new[] { lamp.ToString("D") })));
        await using var run = rig.NewRun();

        var outputs = await ExecuteAsync(rig, factory, run, Inputs(), types: types);

        outputs["Where"].Should().Be(new Reeve.Contracts.Household.RoomRef(room));
        outputs["Lamps"].Should().BeAssignableTo<IEnumerable<DeviceRef>>().Which.Should().Equal(new DeviceRef(lamp));
    }

    [Theory]
    [InlineData("""[{"name":"Value","type":"String"}]""", "Status", "Value")]
    [InlineData("""[{"name":"Result","type":"String"}]""", "Mode", "Mode")]
    public async Task An_input_named_as_an_output_of_a_block_with_dynamic_ports_is_refused_naming_it(string outputPorts, string declaredOutput, string clash)
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory(PooledBlockRig.Block(inputs: [], outputs: [PooledBlockRig.Port(declaredOutput, "String")]) with { HasDynamicPorts = true });
        await using var run = rig.NewRun();

        var failure = await FailureAsync(() => ExecuteAsync(
            rig, factory, run, Inputs(("Value", 1L), ("Mode", "fast"), ("OutputPorts", outputPorts))));

        failure.Should().BeOfType<PooledBlockCodedException>().Which.Code.Should().Be(PooledBlockCodes.PortNameShared);
        failure.Message.Should().Contain($"'{clash}'");
        rig.Scopes.Executed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_native_block_with_dynamic_ports_is_an_action_block()
    {
        await using var rig = await PooledBlockRig.StartAsync();

        var refusal = PluginActionBlock.RefusalOf(rig.Factory(PooledBlockRig.Block(inputs: []) with { HasDynamicPorts = true }));

        refusal.Should().BeNull();
    }

    [Fact]
    public async Task Outputs_are_read_through_the_port_types()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        var types = await PooledBlockRig.TypesOf(factory);
        rig.Scopes.OnExecute = (_, _, _) => Task.FromResult(Outputs(("Result", "done"), ("Count", 3), ("Stamp", "2026-06-04T10:00:00+00:00"), ("Gone", null), ("Extra", new { a = 1 })));
        await using var run = rig.NewRun();

        var outputs = await ExecuteAsync(rig, factory, run, types: types);

        outputs["Result"].Should().Be("done");
        outputs["Count"].Should().Be(3L);
        outputs["Stamp"].Should().Be(new DateTimeOffset(2026, 6, 4, 10, 0, 0, TimeSpan.Zero));
        outputs["Gone"].Should().BeNull();
        outputs["Extra"].Should().BeOfType<JsonElement>().Which.GetProperty("a").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task An_output_that_does_not_read_as_its_port_type_is_a_type_mismatch_naming_the_output()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        var types = await PooledBlockRig.TypesOf(factory);
        rig.Scopes.OnExecute = (_, _, _) => Task.FromResult(Outputs(("Count", "not a number")));
        await using var run = rig.NewRun();

        var failure = await FailureAsync(() => ExecuteAsync(rig, factory, run, types: types));

        failure.Should().BeOfType<PooledBlockCodedException>().Which.Code.Should().Be("block-output-type-mismatch");
        failure.Message.Should().Contain("'Count'").And.NotContain("not a number");
    }

    [Fact]
    public async Task An_input_whose_port_type_cannot_be_written_as_json_fails_coded_naming_the_port()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var descriptor = PooledBlockRig.Block(inputs: [PooledBlockRig.Port("Handle", "Opaque")], outputs: [PooledBlockRig.Port("Result", "String")]);
        var factory = rig.Factory(descriptor);
        var registry = new WorkflowTypeRegistry([new WorkflowTypeRecord("Opaque", typeof(OpaqueValue))]);
        var types = await PooledBlockRig.TypesOf(factory, registry: registry);
        await using var run = rig.NewRun();

        var failure = await FailureAsync(() => ExecuteAsync(rig, factory, run, Inputs(("Handle", new OpaqueValue())), types: types));

        failure.Should().BeOfType<PooledBlockCodedException>().Which.Code.Should().Be("plugin-block-input-not-carried");
        failure.Message.Should().Contain("'Handle'");
        rig.Scopes.Executed.Should().BeEmpty();
    }

    [Fact]
    public async Task An_execution_is_sent_as_block_work()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        rig.Scopes.OnExecute = (_, _, _) => Task.FromResult(Outputs());
        var factory = rig.Factory();
        await using var run = rig.NewRun();

        await ExecuteAsync(rig, factory, run);

        rig.Scopes.Calls.OptionsOf(BlockTargets.Execute).Should().ContainSingle().Which.Work.Should().Be(PoolWork.Blocks);
    }

    [Fact]
    public async Task Executions_carry_the_blocks_owner_and_do_not_take_the_places_of_the_type_s_other_calls()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var release = Gate<bool>();
        rig.Scopes.OnExecute = async (_, _, _) =>
        {
            await release.Task;
            return Outputs();
        };
        var factory = rig.Factory();
        await using var run = rig.NewRun();

        var executions = Enumerable.Range(0, PoolCallLimits.MaxOutstandingPerOwner).Select(_ => ExecuteAsync(rig, factory, run)).ToArray();
        await rig.Scopes.WaitForExecutedAsync(PoolCallLimits.MaxOutstandingPerOwner);
        var scope = await rig.Scopes.OpenAsync();
        await scope.CallAsync(
            ScopeRig.EchoTarget, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty, TimeSpan.FromSeconds(5), CancellationToken.None)
            .WaitAsync(HangGuard);
        release.SetResult(true);
        await Task.WhenAll(executions).WaitAsync(HangGuard);

        rig.Scopes.Calls.OwnersOf(BlockTargets.Execute).Should().OnlyContain(owner => owner == PoolOwners.TypeWork(ScopeRig.TypeId, PoolWork.Blocks));
        rig.Scopes.Calls.OwnersOf(ScopeRig.EchoTarget).Should().ContainSingle().Which.Should().Be(PoolOwners.Type(ScopeRig.TypeId));
    }

    [Fact]
    public async Task The_seventeenth_execution_waits_and_runs_when_a_place_frees()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var places = new SemaphoreSlim(0);
        rig.Scopes.OnExecute = async (_, _, cancellationToken) =>
        {
            await places.WaitAsync(cancellationToken);
            return Outputs();
        };
        var factory = rig.Factory();
        await using var run = rig.NewRun();

        var executions = Enumerable.Range(0, PoolCallLimits.MaxOutstandingPerOwner + 1).Select(_ => ExecuteAsync(rig, factory, run)).ToArray();
        await rig.Scopes.WaitForExecutedAsync(PoolCallLimits.MaxOutstandingPerOwner);
        rig.Scopes.Executed.Should().HaveCount(PoolCallLimits.MaxOutstandingPerOwner);
        places.Release(1);
        await rig.Scopes.WaitForExecutedAsync(PoolCallLimits.MaxOutstandingPerOwner + 1);
        places.Release(PoolCallLimits.MaxOutstandingPerOwner);
        await Task.WhenAll(executions).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task An_execution_has_no_deadline_of_its_own_and_a_cancelled_node_cancels_the_pool_call()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var poolSawCancellation = Gate<bool>();
        rig.Scopes.OnExecute = async (_, _, cancellationToken) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                poolSawCancellation.TrySetResult(true);
                throw;
            }

            return Outputs();
        };
        var factory = rig.Factory();
        await using var run = rig.NewRun();
        using var cancel = new CancellationTokenSource();

        var execution = ExecuteAsync(rig, factory, run, cancellationToken: cancel.Token);
        await rig.Scopes.WaitForExecutedAsync(1);
        rig.Scopes.Time.Advance(PoolDeadlines.Call + TimeSpan.FromSeconds(1));
        execution.IsCompleted.Should().BeFalse();
        await cancel.CancelAsync();

        (await FailureAsync(() => execution)).Should().BeAssignableTo<OperationCanceledException>();
        await poolSawCancellation.Task.WaitAsync(HangGuard);
        rig.Scopes.Calls.OptionsOf(BlockTargets.Execute).Single().Deadline.Should().BeNull();
    }

    [Fact]
    public async Task A_cancelled_engine_token_is_rethrown_as_the_same_cancellation_even_when_the_scope_ended_too()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        await using var run = rig.NewRun();
        await ExecuteAsync(rig, factory, run);
        var binding = rig.Scopes.Bindings.Find(rig.Scopes.Opened.Single().BindingId, rig.Scopes.Replica.ReplicaId)!;
        rig.Scopes.Bindings.Unbind(binding);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var failure = await FailureAsync(() => ExecuteAsync(rig, factory, run, cancellationToken: cancelled.Token));

        failure.Should().BeAssignableTo<OperationCanceledException>().Which.CancellationToken.Should().Be(cancelled.Token);
    }

    [Fact]
    public async Task A_scope_that_ended_while_the_engine_token_is_live_is_pool_loss_and_not_a_cancellation()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        rig.Scopes.OnExecute = async (_, _, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Outputs();
        };
        await using var run = rig.NewRun();
        using var live = new CancellationTokenSource();

        var execution = ExecuteAsync(rig, factory, run, cancellationToken: live.Token);
        await rig.Scopes.WaitForExecutedAsync(1);
        await rig.Scopes.LosePoolAsync();
        var failure = await FailureAsync(() => execution);

        failure.Should().BeOfType<PooledBlockPoolLostException>().Which.Code.Should().Be("plugin-pool-lost");
        failure.Should().NotBeAssignableTo<OperationCanceledException>();
        failure.Should().BeAssignableTo<HttpRequestException>();
    }

    [Fact]
    public async Task The_sandbox_and_create_open_no_scope()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        await using var run = rig.NewRun();

        var sandbox = await rig.SandboxAsync(factory, run);
        _ = factory.Create();

        sandbox.Should().NotBeNull();
        sandbox!.HostServices.Should().BeOfType<PooledBlockHostServices>();
        rig.Scopes.Calls.CountOf(ScopeTargets.Open).Should().Be(0);
        rig.Scopes.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task Each_attempt_opens_or_reuses_the_scope_inside_execute()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        var park = Gate<bool>();
        rig.Scopes.OnExecute = async (_, _, cancellationToken) =>
        {
            if (!park.Task.IsCompleted)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return Outputs();
        };
        await using var run = rig.NewRun();
        var context = await rig.ContextAsync(factory, run);

        var first = factory.Create().ExecuteAsync(Inputs(("Text", "a")), context, CancellationToken.None);
        await rig.Scopes.WaitForExecutedAsync(1);
        await rig.ReplacePoolAsync(2);
        (await FailureAsync(() => first)).Should().BeOfType<PooledBlockPoolLostException>();
        park.SetResult(true);
        await factory.Create().ExecuteAsync(Inputs(("Text", "a")), context, CancellationToken.None).WaitAsync(HangGuard);

        rig.Scopes.Opened.Should().HaveCount(2);
        rig.HostBuilds.Should().Be(1);
    }

    [Fact]
    public async Task A_coded_failure_keeps_its_code()
    {
        var failure = await FailedWithAsync(BlockFailed(BlockFaults.KindCoded, "refused", workflowCode: "my-own-code"));

        failure.Should().BeOfType<PooledBlockCodedException>().Which.Code.Should().Be("my-own-code");
        failure.Message.Should().Be("refused");
    }

    [Fact]
    public async Task An_http_failure_is_an_http_request_exception()
    {
        var failure = await FailedWithAsync(BlockFailed(BlockFaults.KindHttp, "no route"));

        failure.Should().BeOfType<HttpRequestException>();
    }

    [Fact]
    public async Task A_task_cancelled_failure_is_a_task_canceled_exception()
    {
        var failure = await FailedWithAsync(BlockFailed(BlockFaults.KindTaskCancelled, "timed out"));

        failure.Should().BeOfType<TaskCanceledException>();
    }

    [Fact]
    public async Task An_other_failure_names_the_plugin_exception_type()
    {
        var failure = await FailedWithAsync(BlockFailed(BlockFaults.KindOther, "boom", exceptionType: "InvalidOperationException"));

        failure.Should().BeOfType<PooledBlockException>().Which.Message.Should().StartWith("InvalidOperationException:").And.Contain("boom");
    }

    [Fact]
    public async Task An_unknown_block_is_a_plain_block_failure()
    {
        var failure = await FailedWithAsync(new PoolCallException(BlockFaults.Unknown, "The plugin type exports no workflow block 'x'."));

        failure.Should().BeOfType<PooledBlockException>().Which.Message.Should().Contain("exports no workflow block");
    }

    [Fact]
    public async Task A_cancellation_the_plugin_threw_while_the_call_was_live_is_a_plain_block_failure()
    {
        var failure = await FailedWithAsync(new PoolCallException(PluginCallCodes.PluginFailed, "OperationCanceledException: gave up"));

        failure.Should().BeOfType<PooledBlockException>().Which.Message.Should().StartWith("OperationCanceledException:");
        failure.Should().NotBeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    public async Task An_output_that_cannot_be_carried_is_a_type_mismatch_naming_the_output()
    {
        var failure = await FailedWithAsync(Fault(BlockFaults.OutputNotCarried, "The output 'Result' holds a value that cannot be carried as JSON.", (BlockFaults.OutputKey, "Result")));

        failure.Should().BeOfType<PooledBlockCodedException>().Which.Code.Should().Be("block-output-type-mismatch");
        failure.Message.Should().Contain("'Result'");
    }

    [Fact]
    public async Task A_message_from_the_pool_is_cut()
    {
        var failure = await FailedWithAsync(BlockFailed(BlockFaults.KindOther, new string('x', 5000)));

        failure.Message.Length.Should().BeLessThan(2200);
    }

    [Fact]
    public async Task Pool_loss_is_a_coded_http_failure()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        rig.Scopes.OnExecute = async (_, _, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Outputs();
        };
        await using var run = rig.NewRun();

        var execution = ExecuteAsync(rig, factory, run);
        await rig.Scopes.WaitForExecutedAsync(1);
        await rig.Scopes.LosePoolAsync();
        var failure = await FailureAsync(() => execution);

        failure.Should().BeAssignableTo<HttpRequestException>();
        failure.Should().BeAssignableTo<IWorkflowCodedException>().Which.Code.Should().Be("plugin-pool-lost");
    }

    [Fact]
    public async Task A_response_too_large_fails_with_block_output_too_large()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        rig.Scopes.OnExecute = (_, _, _) => Task.FromResult(Outputs(("Result", new string('x', 5 * 1024 * 1024))));
        var factory = rig.Factory();
        await using var run = rig.NewRun();

        var failure = await FailureAsync(() => ExecuteAsync(rig, factory, run));

        failure.Should().BeOfType<PooledBlockCodedException>().Which.Code.Should().Be("block-output-too-large");
        failure.Message.Should().Contain("one pool call").And.Contain("1048576").And.NotContain("xxxx");
        await ExecuteAfterwardsAsync(rig, factory, run);
    }

    [Fact]
    public async Task A_request_too_large_fails_with_plugin_block_input_too_large()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        await using var run = rig.NewRun();

        var failure = await FailureAsync(() => ExecuteAsync(rig, factory, run, Inputs(("Text", new string('x', 2 * 1024 * 1024)))));

        failure.Should().BeOfType<PooledBlockCodedException>().Which.Code.Should().Be("plugin-block-input-too-large");
        failure.Message.Should().Contain("one pool call").And.Contain("1048576").And.NotContain("xxxx");
        rig.Scopes.Executed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_fault_s_data_reaches_the_caller_of_a_scope_call()
    {
        await using var rig = await ScopeRig.StartAsync();
        rig.OnExecute = (_, _, _) => throw Fault("fixture_fault", "The fixture refused.", ("alpha", "one"), ("beta", "two"));
        var scope = await rig.OpenAsync();

        var failure = await FailureAsync(() => scope.CallAsync(
            BlockTargets.Execute,
            new BlockExecuteRequest("b", new Dictionary<string, JsonElement>(), null, Guid.NewGuid(), Guid.NewGuid(), [], null, null, DateTimeOffset.UnixEpoch),
            PoolPluginJson.Default.BlockExecuteRequest,
            PoolPluginJson.Default.BlockExecuteResponse,
            null,
            CancellationToken.None));

        var call = failure.Should().BeOfType<PooledPluginCallException>().Subject;
        call.Code.Should().Be("fixture_fault");
        call.Data.Should().Contain(new KeyValuePair<string, string>("alpha", "one")).And.Contain(new KeyValuePair<string, string>("beta", "two"));
    }

    [Fact]
    public async Task A_proxy_executed_outside_the_pooled_sandbox_is_refused()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory();
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = Substitute.For<Microsoft.Extensions.Logging.ILogger>(),
            Services = Substitute.For<IServiceProvider>(),
            HostServices = Substitute.For<IWorkflowHostServices>(),
        };

        var failure = await FailureAsync(() => factory.Create().ExecuteAsync(Inputs(), context, CancellationToken.None));

        failure.Should().BeOfType<InvalidOperationException>();
        rig.Scopes.Opened.Should().BeEmpty();
    }

    private sealed class OpaqueValue;

    private static async Task<Exception> FailedWithAsync(PoolCallException fault)
    {
        await using var rig = await PooledBlockRig.StartAsync();
        rig.Scopes.OnExecute = (_, _, _) => throw fault;
        var factory = rig.Factory();
        await using var run = rig.NewRun();
        return await FailureAsync(() => ExecuteAsync(rig, factory, run));
    }

    private static async Task ExecuteAfterwardsAsync(PooledBlockRig rig, PooledWorkflowBlockFactory factory, AsyncServiceScope run)
    {
        rig.Scopes.OnExecute = (_, _, _) => Task.FromResult(Outputs(("Result", "fine")));
        ((JsonElement)(await ExecuteAsync(rig, factory, run))["Result"]!).GetString().Should().Be("fine");
    }

    [Fact]
    public async Task A_block_of_a_type_in_a_pool_that_is_not_connected_fails_with_plugin_pool_lost_at_once_while_default_is_published()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        rig.Scopes.AddPool("second");
        rig.Scopes.Assignments.Assign(ScopeRig.TypeId, "second");
        var factory = rig.Factory();
        await using var run = rig.NewRun();

        var failure = await FailureAsync(() => ExecuteAsync(rig, factory, run));

        failure.Should().BeOfType<PooledBlockPoolLostException>();
        ((IWorkflowCodedException)failure).Code.Should().Be(PooledBlockCodes.PoolLost);
        failure.Should().BeAssignableTo<HttpRequestException>("the executor retries it");
        failure.Message.Should().Contain("'second'").And.Contain("not connected");
        rig.Scopes.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task A_later_execution_of_the_run_opens_again_and_runs_once_the_pool_is_published_after_the_failure()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var second = rig.Scopes.AddPool("second");
        rig.Scopes.Assignments.Assign(ScopeRig.TypeId, "second");
        var factory = rig.Factory();
        await using var run = rig.NewRun();
        (await FailureAsync(() => ExecuteAsync(rig, factory, run))).Should().BeOfType<PooledBlockPoolLostException>();
        rig.Scopes.Opened.Should().BeEmpty();

        await second.PublishAsync();
        await ExecuteAsync(rig, factory, run);

        rig.Scopes.OpenedIn.Should().ContainSingle().Which.PoolId.Should().Be("second");
        second.Calls.CountOf(BlockTargets.Execute).Should().Be(1);
        rig.Scopes.Calls.CountOf(BlockTargets.Execute).Should().Be(0);
    }

    [Fact]
    public async Task A_block_run_whose_type_moved_reopens_its_scope_in_the_second_pool_at_its_next_execution()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var second = rig.Scopes.AddPool("second");
        await second.PublishAsync();
        var factory = rig.Factory();
        await using var run = rig.NewRun();
        await ExecuteAsync(rig, factory, run);
        rig.Scopes.Assignments.Assign(ScopeRig.TypeId, "second");

        var ended = await rig.Scopes.Scopes.EndMisplacedAsync(CancellationToken.None).WaitAsync(HangGuard);
        await ExecuteAsync(rig, factory, run);

        ended.Should().Be(1);
        rig.Scopes.OpenedIn.Select(entry => entry.PoolId).Should().Equal(PoolIds.Default, "second");
        rig.Scopes.Calls.CountOf(BlockTargets.Execute).Should().Be(1);
        second.Calls.CountOf(BlockTargets.Execute).Should().Be(1);
    }

    [GeneratedRegex(@"(Z|[+-]\d\d:\d\d)$", RegexOptions.CultureInvariant)]
    private static partial Regex OffsetText();
}
