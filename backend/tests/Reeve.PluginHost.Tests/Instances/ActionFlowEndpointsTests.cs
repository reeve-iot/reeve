using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.PluginHost.Tests.Types;
using Xunit;

namespace Reeve.PluginHost.Tests.Instances;

public sealed class ActionFlowEndpointsTests
{
    private static async Task<(Guid Instance, Guid Binding)> CreatedAsync(PoolRig rig, IReadOnlyList<string>? facades = null, params (string Key, string Value)[] config)
    {
        var instance = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(instance, null, config));
        var binding = Guid.NewGuid();
        await rig.OpenScopeAsync(binding, subjectId: instance, facades: facades);
        return (instance, binding);
    }

    [Fact]
    public async Task Action_start_and_ended_run_on_the_instance()
    {
        await using var rig = await PoolRig.StartAsync();
        var (instance, binding) = await CreatedAsync(rig);

        var start = await Guarded.For(FlowCalls.ActionStartAsync(rig, instance, "pair"), "the action start");
        await Guarded.For(FlowCalls.ActionEndedAsync(rig, instance, "pair", "flow-7", FlowEndReason.Expired), "the action end");
        var log = await Guarded.For(FlowCalls.ActionSubmitAsync(rig, binding, instance, "pair", "ended-log"), "the log read");

        start.Step!.Id.Should().Be("start");
        start.Step.Title.Should().Be("Pair");
        start.Step.Mode.Should().Be(FlowStepMode.Form);
        log.Message.Should().Be("flow-7:Expired");
    }

    [Fact]
    public async Task Action_submit_runs_the_instance_s_flow_with_the_scope_s_host_services()
    {
        var asked = new List<Guid>();
        await using var rig = await PoolRig.StartAsync(beforeStart: rig => rig.Pair.A.Handle(
            SceneTargets.List,
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.SceneListResponse,
            (request, _, _) =>
            {
                lock (asked)
                {
                    asked.Add(request.InstanceId);
                }

                return Task.FromResult(new SceneListResponse(JsonElement.Parse("[]")));
            }));
        var (instance, granted) = await CreatedAsync(rig, ["scenes"]);
        var denied = Guid.NewGuid();
        await rig.OpenScopeAsync(denied, subjectId: instance);
        var answers = FlowCalls.Answers(("facade", "scenes.list"));

        var allowed = await Guarded.For(FlowCalls.ActionSubmitAsync(rig, granted, instance, "pair", "facade", answers), "the granted step");
        var refused = await Guarded.For(FlowCalls.ActionSubmitAsync(rig, denied, instance, "pair", "facade", answers), "the denied step");

        allowed.Message.Should().Be("facade-result:[]");
        refused.Message.Should().StartWith("facade-error:").And.Contain("NullReferenceException");
        lock (asked)
        {
            asked.Should().Equal(instance);
        }
    }

    [Fact]
    public async Task Action_submit_answers_the_result_kinds_and_the_context_of_the_instance()
    {
        await using var rig = await PoolRig.StartAsync();
        var (instance, binding) = await CreatedAsync(rig);

        var context = await Guarded.For(FlowCalls.ActionSubmitAsync(rig, binding, instance, "pair", "context", context: FlowCalls.ActionContext("action-4")), "the context step");
        var finish = await Guarded.For(FlowCalls.ActionSubmitAsync(rig, binding, instance, "pair", "finish"), "the finish step");
        var unknown = await Guarded.For(FlowCalls.ActionSubmitAsync(rig, binding, instance, "pair", "anything-else"), "the unknown step");

        context.Message.Should().Be($"action-4|{FlowCalls.UserId}|{instance}|pair");
        finish.Kind.Should().Be(FlowResultKind.Finish);
        finish.FinalConfig!["host"].GetString().Should().Be("example");
        unknown.Kind.Should().Be(FlowResultKind.Finish);
        unknown.FinalConfig.Should().BeEmpty();
    }

    [Fact]
    public async Task An_action_submit_naming_another_instance_than_the_scope_s_subject_is_refused_before_plugin_code()
    {
        await using var rig = await PoolRig.StartAsync();
        var (instance, _) = await CreatedAsync(rig, null, ("actions-mode", "throw"));
        var other = Guid.NewGuid();
        var binding = Guid.NewGuid();
        await rig.OpenScopeAsync(binding, subjectId: other);

        var act = () => FlowCalls.ActionSubmitAsync(rig, binding, instance, "pair", "finish");

        var failure = (await act.Should().ThrowAsync<PoolCallException>()).Which;
        failure.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        failure.Message.Should().Be($"The binding subject {other:N} is not the instance {instance:N}");
    }

    [Fact]
    public async Task An_action_of_an_instance_that_is_not_running_answers_instance_unknown()
    {
        await using var rig = await PoolRig.StartAsync();
        var missing = Guid.NewGuid();
        var binding = Guid.NewGuid();
        await rig.OpenScopeAsync(binding, subjectId: missing);

        var start = () => FlowCalls.ActionStartAsync(rig, missing, "pair");
        var ended = () => FlowCalls.ActionEndedAsync(rig, missing, "pair", "flow-1", FlowEndReason.Aborted);
        var submit = () => FlowCalls.ActionSubmitAsync(rig, binding, missing, "pair", "finish");
        var unbound = () => FlowCalls.ActionSubmitAsync(rig, Guid.NewGuid(), missing, "pair", "finish");

        (await start.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        (await ended.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        var refused = (await submit.Should().ThrowAsync<PoolCallException>()).Which;
        refused.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        refused.Message.Should().Contain(missing.ToString("N"));
        (await unbound.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task An_unknown_action_id_answers_flow_unknown_and_an_end_hook_for_it_succeeds()
    {
        await using var rig = await PoolRig.StartAsync();
        var (instance, binding) = await CreatedAsync(rig);

        var start = () => FlowCalls.ActionStartAsync(rig, instance, "other");
        var submit = () => FlowCalls.ActionSubmitAsync(rig, binding, instance, "other", "finish");

        (await start.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.FlowUnknown);
        var refused = (await submit.Should().ThrowAsync<PoolCallException>()).Which;
        refused.Code.Should().Be(PluginCallCodes.FlowUnknown);
        refused.Message.Should().Contain(instance.ToString("N")).And.Contain("'other'");
        await Guarded.For(FlowCalls.ActionEndedAsync(rig, instance, "other", "flow-1", FlowEndReason.Aborted), "the end hook");
    }

    [Fact]
    public async Task An_action_submit_whose_scope_grant_is_of_another_plugin_type_than_the_instance_is_refused_before_plugin_code()
    {
        await using var rig = await PoolRig.StartAsync();
        var (instance, _) = await CreatedAsync(rig, null, ("actions-mode", "throw"));
        var binding = Guid.NewGuid();
        await rig.OpenScopeAsync(binding, pluginTypeId: "pool-fixture-repair", subjectId: instance);

        var submit = () => FlowCalls.ActionSubmitAsync(rig, binding, instance, "pair", "finish");

        var failure = (await submit.Should().ThrowAsync<PoolCallException>()).Which;
        failure.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        failure.Message.Should().Contain("pool-fixture-repair");
    }

    [Fact]
    public async Task An_instance_without_action_flows_answers_capability_missing_and_its_end_hook_succeeds()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = Guid.NewGuid();
        await rig.CreateAsync(rig.BareCreateRequest(instance));
        var binding = Guid.NewGuid();
        await rig.OpenScopeAsync(binding, subjectId: instance);

        var start = () => FlowCalls.ActionStartAsync(rig, instance, "pair");
        var submit = () => FlowCalls.ActionSubmitAsync(rig, binding, instance, "pair", "finish");

        (await start.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.CapabilityMissing);
        var refused = (await submit.Should().ThrowAsync<PoolCallException>()).Which;
        refused.Code.Should().Be(PluginCallCodes.CapabilityMissing);
        refused.Message.Should().Contain(instance.ToString("N"));
        await Guarded.For(FlowCalls.ActionEndedAsync(rig, instance, "pair", "flow-1", FlowEndReason.Aborted), "the end hook");
    }
}
