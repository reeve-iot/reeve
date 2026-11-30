using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

public sealed partial class ConfigFlowOrchestratorTests
{
    private sealed record StaleEndHarness(
        InMemoryConfigFlowStore Store,
        ReplicaProcess Peer,
        FlowEndClaims Claims,
        IPluginManagementService Management,
        ConfigFlowOrchestrator Orchestrator,
        string FlowId,
        string StepId = "step1");

    private static async Task<StaleEndHarness> StartFlowAdoptedByPeerDuringItsStepAsync(
        Func<CancellationToken, Task<ConfigFlowResult>> step, int submitTimeoutMs = 30_000)
    {
        var store = new InMemoryConfigFlowStore();
        var stale = new ReplicaProcess("stale", Guid.NewGuid());
        var peer = new ReplicaProcess("peer", Guid.NewGuid());
        var claims = new FlowEndClaims();
        var management = Substitute.For<IPluginManagementService>();
        var factory = new ScriptedFactory(async (context, ct) =>
        {
            await store.ChangeOwnerAsync(context.FlowId, stale, peer, CancellationToken.None);
            return await step(ct);
        });
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), managementService: management,
            submitTimeoutMs: submitTimeoutMs, replicaRelay: RelayAt(stale), redis: claims.Multiplexer);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        return new StaleEndHarness(store, peer, claims, management, orchestrator, flowId);
    }

    private static async Task<StaleEndHarness> StartActionFlowAdoptedByPeerDuringItsStepAsync(
        Func<Task<ConfigFlowResult>> step, int submitTimeoutMs = 30_000)
    {
        var store = new InMemoryConfigFlowStore();
        var stale = new ReplicaProcess("stale", Guid.NewGuid());
        var peer = new ReplicaProcess("peer", Guid.NewGuid());
        var claims = new FlowEndClaims();
        var management = Substitute.For<IPluginManagementService>();
        var plugin = new ScriptedActionPlugin(async context =>
        {
            await store.ChangeOwnerAsync(context.FlowId, stale, peer, CancellationToken.None);
            return await step();
        });
        var factory = new ActionFlowFactory();
        var instanceId = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(plugin);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        instanceManager.GetPluginTypeIdAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<string?>(factory.PluginTypeId));
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), managementService: management,
            pluginInstanceManager: instanceManager, submitTimeoutMs: submitTimeoutMs, replicaRelay: RelayAt(stale), redis: claims.Multiplexer);
        var (flowId, _) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);
        return new StaleEndHarness(store, peer, claims, management, orchestrator, flowId, "a-step1");
    }

    internal static ConfigFlowResult UnrecognisedFlowResult()
    {
        var module = System.Reflection.Emit.AssemblyBuilder
            .DefineDynamicAssembly(new System.Reflection.AssemblyName("UnrecognisedFlowResults"), System.Reflection.Emit.AssemblyBuilderAccess.Run)
            .DefineDynamicModule("UnrecognisedFlowResults");
        var type = module.DefineType("Unrecognised", System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Sealed, typeof(ConfigFlowResult));
        var copy = typeof(ConfigFlowResult).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, [typeof(ConfigFlowResult)])!;
        var ctor = type.DefineConstructor(System.Reflection.MethodAttributes.Public, System.Reflection.CallingConventions.Standard, Type.EmptyTypes).GetILGenerator();
        ctor.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        ctor.Emit(System.Reflection.Emit.OpCodes.Ldnull);
        ctor.Emit(System.Reflection.Emit.OpCodes.Call, copy);
        ctor.Emit(System.Reflection.Emit.OpCodes.Ret);
        var clone = type.DefineMethod("<Clone>$",
            System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual | System.Reflection.MethodAttributes.HideBySig,
            typeof(ConfigFlowResult), Type.EmptyTypes).GetILGenerator();
        clone.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        clone.Emit(System.Reflection.Emit.OpCodes.Ret);
        return (ConfigFlowResult)Activator.CreateInstance(type.CreateType())!;
    }

    private static async Task ShouldRefuseTheStaleEndAsync(StaleEndHarness harness)
    {
        var submit = () => harness.Orchestrator.SubmitAsync(
            TestUserId, harness.FlowId, harness.StepId, new Dictionary<string, object?>(), CancellationToken.None);

        await submit.Should().ThrowAsync<FlowOwnerLostException>();
        var stored = await harness.Store.GetAsync(harness.FlowId, CancellationToken.None);
        stored.Should().NotBeNull("the stale owner's end must not remove the adopter's flow");
        stored!.Owner.Should().Be(harness.Peer);
        harness.Claims.Keys.Should().NotContain(ConfigFlowOrchestrator.TombstoneKey(harness.FlowId), "the adopter's flow is not claimed ended");
    }

    [Fact]
    public async Task A_stale_owners_error_does_not_end_a_flow_a_peer_adopted_meanwhile()
    {
        var harness = await StartFlowAdoptedByPeerDuringItsStepAsync(
            _ => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error("unreachable from this replica")));

        await ShouldRefuseTheStaleEndAsync(harness);
    }

    [Fact]
    public async Task A_stale_owners_cooperative_timeout_does_not_end_a_flow_a_peer_adopted_meanwhile()
    {
        var harness = await StartFlowAdoptedByPeerDuringItsStepAsync(async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new ConfigFlowResult.Error("never");
        }, submitTimeoutMs: 200);

        await ShouldRefuseTheStaleEndAsync(harness);
    }

    [Fact]
    public async Task A_stale_owners_hard_timeout_does_not_end_a_flow_a_peer_adopted_meanwhile()
    {
        var harness = await StartFlowAdoptedByPeerDuringItsStepAsync(
            _ => new TaskCompletionSource<ConfigFlowResult>().Task, submitTimeoutMs: 200);

        await ShouldRefuseTheStaleEndAsync(harness);
    }

    [Fact]
    public async Task A_stale_owners_crash_does_not_end_a_flow_a_peer_adopted_meanwhile()
    {
        var harness = await StartFlowAdoptedByPeerDuringItsStepAsync(
            _ => throw new InvalidOperationException("boom"));

        await ShouldRefuseTheStaleEndAsync(harness);
    }

    [Fact]
    public async Task A_stale_owners_action_flow_crash_does_not_end_a_flow_a_peer_adopted_meanwhile()
    {
        var harness = await StartActionFlowAdoptedByPeerDuringItsStepAsync(
            () => throw new InvalidOperationException("boom"));

        await ShouldRefuseTheStaleEndAsync(harness);
    }

    [Fact]
    public async Task A_stale_owners_action_flow_timeout_does_not_end_a_flow_a_peer_adopted_meanwhile()
    {
        var harness = await StartActionFlowAdoptedByPeerDuringItsStepAsync(
            () => new TaskCompletionSource<ConfigFlowResult>().Task, submitTimeoutMs: 200);

        await ShouldRefuseTheStaleEndAsync(harness);
    }

    [Fact]
    public async Task A_stale_owners_unrecognised_result_does_not_end_a_flow_a_peer_adopted_meanwhile()
    {
        var harness = await StartFlowAdoptedByPeerDuringItsStepAsync(
            _ => Task.FromResult<ConfigFlowResult>(UnrecognisedFlowResult()));

        await ShouldRefuseTheStaleEndAsync(harness);
    }

    [Fact]
    public async Task A_stale_owners_finish_creates_no_instance_and_leaves_the_flow_to_the_peer()
    {
        var harness = await StartFlowAdoptedByPeerDuringItsStepAsync(
            _ => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new Dictionary<string, object?> { ["name"] = "kitchen" })));

        await ShouldRefuseTheStaleEndAsync(harness);

        await harness.Management.DidNotReceiveWithAnyArgs().CreateInstanceAsync(default, default!, default, default);
    }

    [Fact]
    public async Task The_owners_error_ends_the_flow()
    {
        var store = new InMemoryConfigFlowStore();
        var claims = new FlowEndClaims();
        var factory = new ScriptedFactory((_, _) => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error("nope")));
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), redis: claims.Multiplexer);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        (await store.GetAsync(flowId, CancellationToken.None)).Should().BeNull();
        claims.Keys.Should().Contain(ConfigFlowOrchestrator.TombstoneKey(flowId));
    }
}
