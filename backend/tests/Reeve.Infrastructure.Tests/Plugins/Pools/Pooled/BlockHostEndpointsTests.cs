using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class BlockHostEndpointsTests
{
    private static readonly Guid Subject = PluginExtensionGrantScope.DeriveInstanceId(ScopeRig.TypeId);

    private static BlockTypeDescriptor SecretBlock() =>
        PooledBlockRig.Block(
            inputs: [PooledBlockRig.Port("Headers", "Map<String,String>", sensitive: true), PooledBlockRig.Port("Text", "String")],
            outputs: [PooledBlockRig.Port("Result", "String")]);

    private static IReadOnlyDictionary<string, object?> Held(string value = "stored") =>
        PooledWorkflowBlockPluginTests.Inputs(("Headers", new Dictionary<string, string> { ["Authorization"] = value }), ("Text", "t"));

    private static async Task<JsonElement> RevealAsync(ScopeRig rig, Guid bindingId, Guid handle, string input, Guid? subject = null) =>
        await rig.HostCallAsync(
            BlockHostTargets.RevealSecret,
            new BlockSecretRevealRequest(subject ?? Subject, handle, input),
            PoolPluginJson.Default.BlockSecretRevealRequest,
            bindingId);

    private static Guid BindingOfLatestScope(ScopeRig rig) => rig.Opened.Last().BindingId;

    [Fact]
    public async Task A_reveal_uses_only_the_value_the_backend_sent()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var secrets = new RecordingSecrets();
        JsonElement answer = default;
        rig.Scopes.OnExecute = async (request, _, _) =>
        {
            answer = await RevealAsync(rig.Scopes, BindingOfLatestScope(rig.Scopes), request.RevealHandle!.Value, "Headers");
            return PooledWorkflowBlockPluginTests.Outputs();
        };
        var factory = rig.Factory(SecretBlock());
        await using var run = rig.NewRun();

        await PooledWorkflowBlockPluginTests.ExecuteAsync(rig, factory, run, Held(), secrets: secrets);

        answer.GetProperty("values").GetProperty("Authorization").GetString().Should().Be("revealed");
        secrets.Asked.Should().ContainSingle().Which.Should().Be(("Headers", "stored"));
        rig.Scopes.Executed.Single().RevealHandle.Should().NotBeNull();
    }

    [Fact]
    public async Task No_handle_is_opened_when_the_inputs_hold_no_sensitive_input()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var factory = rig.Factory(SecretBlock());
        await using var run = rig.NewRun();

        await PooledWorkflowBlockPluginTests.ExecuteAsync(rig, factory, run, PooledWorkflowBlockPluginTests.Inputs(("Text", "t")));

        rig.Scopes.Executed.Single().RevealHandle.Should().BeNull();
    }

    [Fact]
    public async Task A_reveal_of_an_input_the_backend_did_not_send_answers_no_values()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var secrets = new RecordingSecrets();
        JsonElement answer = default;
        rig.Scopes.OnExecute = async (request, _, _) =>
        {
            answer = await RevealAsync(rig.Scopes, BindingOfLatestScope(rig.Scopes), request.RevealHandle!.Value, "Other");
            return PooledWorkflowBlockPluginTests.Outputs();
        };
        var factory = rig.Factory(SecretBlock());
        await using var run = rig.NewRun();

        await PooledWorkflowBlockPluginTests.ExecuteAsync(rig, factory, run, Held(), secrets: secrets);

        (!answer.TryGetProperty("values", out var values) || values.ValueKind == JsonValueKind.Null).Should().BeTrue();
        secrets.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task A_library_refusal_keeps_its_workflow_code()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var secrets = new RecordingSecrets { Refuse = new RefusedReveal("secret-unresolved") };
        PoolCallException? fault = null;
        rig.Scopes.OnExecute = async (request, _, _) =>
        {
            try
            {
                await RevealAsync(rig.Scopes, BindingOfLatestScope(rig.Scopes), request.RevealHandle!.Value, "Headers");
            }
            catch (PoolCallException exception)
            {
                fault = exception;
            }

            return PooledWorkflowBlockPluginTests.Outputs();
        };
        var factory = rig.Factory(SecretBlock());
        await using var run = rig.NewRun();

        await PooledWorkflowBlockPluginTests.ExecuteAsync(rig, factory, run, Held(), secrets: secrets);

        fault.Should().NotBeNull();
        fault!.Data[BlockFaults.WorkflowCodeKey].Should().Be("secret-unresolved");
    }

    [Fact]
    public async Task A_reveal_under_another_binding_is_refused()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        await using var other = rig.NewRun();
        var factory = rig.Factory(SecretBlock());
        await PooledWorkflowBlockPluginTests.ExecuteAsync(rig, factory, other, Held());
        var otherBinding = BindingOfLatestScope(rig.Scopes);
        PoolCallException? fault = null;
        rig.Scopes.OnExecute = async (request, _, _) =>
        {
            try
            {
                await RevealAsync(rig.Scopes, otherBinding, request.RevealHandle!.Value, "Headers");
            }
            catch (PoolCallException exception)
            {
                fault = exception;
            }

            return PooledWorkflowBlockPluginTests.Outputs();
        };
        await using var run = rig.NewRun();

        await PooledWorkflowBlockPluginTests.ExecuteAsync(rig, factory, run, Held(), secrets: new RecordingSecrets());

        rig.Scopes.Opened.Should().HaveCount(2);
        fault.Should().NotBeNull();
        fault!.Code.Should().Be(HandleCodes.Unknown);
    }

    [Fact]
    public async Task A_reveal_after_the_execution_ended_is_refused()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        Guid handle = default;
        rig.Scopes.OnExecute = (request, _, _) =>
        {
            handle = request.RevealHandle!.Value;
            return Task.FromResult(PooledWorkflowBlockPluginTests.Outputs());
        };
        var factory = rig.Factory(SecretBlock());
        await using var run = rig.NewRun();
        await PooledWorkflowBlockPluginTests.ExecuteAsync(rig, factory, run, Held(), secrets: new RecordingSecrets());

        var failure = await PooledWorkflowBlockPluginTests.FailureAsync(() => RevealAsync(rig.Scopes, BindingOfLatestScope(rig.Scopes), handle, "Headers"));

        failure.Should().BeOfType<PoolCallException>().Which.Code.Should().Be(HandleCodes.Unknown);
    }

    [Fact]
    public async Task A_reveal_by_an_instance_binding_is_refused()
    {
        await using var rig = await PooledBlockRig.StartAsync();
        var instance = new PooledBinding(PooledBindingKind.Instance, ScopeRig.TypeId, Subject, rig.Scopes.Replica.ReplicaId, PoolHostFakes.Create().Host);
        rig.Scopes.Bindings.Bind(instance);
        PoolCallException? fault = null;
        rig.Scopes.OnExecute = async (request, _, _) =>
        {
            try
            {
                await RevealAsync(rig.Scopes, instance.BindingId, request.RevealHandle!.Value, "Headers");
            }
            catch (PoolCallException exception)
            {
                fault = exception;
            }

            return PooledWorkflowBlockPluginTests.Outputs();
        };
        var factory = rig.Factory(SecretBlock());
        await using var run = rig.NewRun();

        await PooledWorkflowBlockPluginTests.ExecuteAsync(rig, factory, run, Held(), secrets: new RecordingSecrets());
        rig.Scopes.Bindings.Unbind(instance);

        fault.Should().NotBeNull();
        fault!.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
    }

    private sealed class RefusedReveal(string code) : Exception("The secret cannot be resolved."), IWorkflowCodedException
    {
        public string Code => code;
    }

    private sealed class RecordingSecrets : IWorkflowBlockSecrets
    {
        public List<(string Input, string Value)> Asked { get; } = [];

        public Exception? Refuse { get; init; }

        public ValueTask<IReadOnlyDictionary<string, string>> RevealAsync(
            string input, IReadOnlyDictionary<string, string> value, CancellationToken cancellationToken)
        {
            if (Refuse is not null)
            {
                throw Refuse;
            }

            Asked.Add((input, value["Authorization"]));
            return ValueTask.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["Authorization"] = "revealed" });
        }
    }
}
