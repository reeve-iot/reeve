using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Egress;
using Reeve.PluginHost.Types;
using Xunit;

namespace Reeve.PluginHost.Tests.Types;

public sealed class FlowTypeEndpointsTests
{
    private const string Fixture = "pool-fixture";
    private const string Bare = "pool-fixture-bare";
    private const string NoFlows = "pool-fixture-no-flows";
    private const string Created = "pool-fixture-repair";

    [Fact]
    public async Task Config_start_answers_the_factory_s_start_step()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig);

        var answer = await Guarded.For(FlowCalls.ConfigStartAsync(rig, binding), "the config start");

        var step = answer.Step.Should().NotBeNull().And.Subject.As<FlowStep>();
        step.Id.Should().Be("start");
        step.Title.Should().Be("Start");
        step.Description.Should().Be("Describe");
        step.Mode.Should().Be(FlowStepMode.Form);
        step.Fields.Should().ContainSingle().Which.Name.Should().Be("host");
        step.AllowBack.Should().BeFalse();
    }

    [Fact]
    public async Task A_factory_without_a_start_step_answers_no_step()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig, NoFlows);

        var answer = await Guarded.For(FlowCalls.ConfigStartAsync(rig, binding), "the config start");

        answer.Step.Should().BeNull();
    }

    [Fact]
    public async Task A_type_without_a_config_flow_answers_capability_missing()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig, Bare);

        var start = () => FlowCalls.ConfigStartAsync(rig, binding);
        var submit = () => FlowCalls.ConfigSubmitAsync(rig, binding, "next");
        var ended = () => FlowCalls.ConfigEndedAsync(rig, binding, "flow-1", FlowEndReason.Aborted);

        (await start.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.CapabilityMissing);
        (await submit.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.CapabilityMissing);
        (await ended.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.CapabilityMissing);
    }

    [Theory]
    [InlineData("next", FlowResultKind.Next)]
    [InlineData("finish", FlowResultKind.Finish)]
    [InlineData("retry", FlowResultKind.Retry)]
    [InlineData("error", FlowResultKind.Error)]
    [InlineData("poll", FlowResultKind.Poll)]
    public async Task Config_submit_runs_the_step_and_answers_each_result_kind(string stepId, FlowResultKind kind)
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig);

        var result = await Guarded.For(FlowCalls.ConfigSubmitAsync(rig, binding, stepId), "the config submit");

        result.Kind.Should().Be(kind);
        switch (kind)
        {
            case FlowResultKind.Next:
                result.Step!.Id.Should().Be("second");
                result.FinalConfig.Should().BeNull();
                break;
            case FlowResultKind.Finish:
                result.FinalConfig!["host"].GetString().Should().Be("example");
                result.FinalConfig["port"].GetInt32().Should().Be(8080);
                result.FinalConfig["enabled"].GetBoolean().Should().BeTrue();
                result.FinalConfig["nothing"].ValueKind.Should().Be(JsonValueKind.Null);
                result.Step.Should().BeNull();
                break;
            case FlowResultKind.Retry:
                result.Message.Should().Be("again");
                break;
            case FlowResultKind.Error:
                result.Message.Should().Be("broken");
                break;
            case FlowResultKind.Poll:
                result.StepId.Should().Be("wait");
                result.IntervalMs.Should().Be(500);
                break;
        }
    }

    [Fact]
    public async Task A_step_id_the_plugin_does_not_know_is_the_plugin_s_own_error()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig);

        var result = await Guarded.For(FlowCalls.ConfigSubmitAsync(rig, binding, "no-such-step"), "the config submit");

        result.Kind.Should().Be(FlowResultKind.Error);
        result.Message.Should().Contain("no-such-step");
    }

    [Fact]
    public async Task Config_ended_reaches_the_factory_with_the_flow_id_and_reason()
    {
        await using var rig = await PoolRig.StartAsync();
        var first = await OpenAsync(rig);
        var second = await OpenAsync(rig);

        await Guarded.For(FlowCalls.ConfigEndedAsync(rig, first, "flow-9", FlowEndReason.TimedOut), "the end hook");
        await Guarded.For(FlowCalls.ConfigEndedAsync(rig, first, "flow-10", FlowEndReason.Failed), "the end hook");
        var log = await Guarded.For(FlowCalls.ConfigSubmitAsync(rig, second, "ended-log"), "the log read");

        log.Message.Should().Be("flow-9:TimedOut,flow-10:Failed");
    }

    [Fact]
    public async Task Repair_start_and_submit_find_the_flow_by_id()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = Guid.NewGuid();
        var binding = await OpenAsync(rig, subjectId: instance);
        var issue = Guid.NewGuid();

        var start = await Guarded.For(FlowCalls.RepairStartAsync(rig, binding, "fixture-repair"), "the repair start");
        var submit = await Guarded.For(
            FlowCalls.RepairSubmitAsync(rig, binding, "fixture-repair", "context", context: FlowCalls.RepairContext(instance, issue, "repair-7")),
            "the repair submit");

        start.Step!.Id.Should().Be("repair-start");
        start.Step.Description.Should().Be("Repair it");
        submit.Kind.Should().Be(FlowResultKind.Retry);
        submit.Message.Should().Be($"repair-7|{FlowCalls.UserId}|{instance}|{issue}|fixture-repair");
    }

    [Fact]
    public async Task An_unknown_repair_flow_id_answers_flow_unknown()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = Guid.NewGuid();
        var binding = await OpenAsync(rig, subjectId: instance);

        var start = () => FlowCalls.RepairStartAsync(rig, binding, "other-repair");
        var submit = () => FlowCalls.RepairSubmitAsync(rig, binding, "other-repair", "finish", context: FlowCalls.RepairContext(instance));

        (await start.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.FlowUnknown);
        (await submit.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.FlowUnknown);
    }

    [Theory]
    [InlineData(Bare)]
    [InlineData(NoFlows)]
    public async Task A_type_without_repair_flows_answers_capability_missing(string pluginTypeId)
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = Guid.NewGuid();
        var binding = await OpenAsync(rig, pluginTypeId, instance);

        var start = () => FlowCalls.RepairStartAsync(rig, binding, "fixture-repair");
        var submit = () => FlowCalls.RepairSubmitAsync(rig, binding, "fixture-repair", "finish", context: FlowCalls.RepairContext(instance));

        (await start.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.CapabilityMissing);
        (await submit.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.CapabilityMissing);
    }

    [Fact]
    public async Task Answers_reach_the_plugin_as_string_null_or_json_element()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig);
        var answers = FlowCalls.Answers(("s", "text"), ("n", 42), ("o", new { a = 1 }), ("a", new[] { 1, 2 }), ("z", null), ("b", true));

        var types = await Guarded.For(FlowCalls.ConfigSubmitAsync(rig, binding, "types", answers), "the types step");
        var values = await Guarded.For(FlowCalls.ConfigSubmitAsync(rig, binding, "values", answers), "the values step");

        types.Message.Should().Be("a:JsonElement;b:JsonElement;n:JsonElement;o:JsonElement;s:String;z:null");
        values.Message.Should().Be("a=[1,2];b=True;n=42;o={\"a\":1};s=text;z=");
    }

    [Fact]
    public async Task Prior_step_answers_reach_the_plugin_by_step()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig);
        var prior = FlowCalls.Prior(
            ("one", FlowCalls.Answers(("a", "x"), ("b", 2))),
            ("two", FlowCalls.Answers(("c", null))));

        var result = await Guarded.For(FlowCalls.ConfigSubmitAsync(rig, binding, "prior", context: FlowCalls.ConfigContext(prior: prior)), "the prior step");

        result.Message.Should().Be("one.a=x:String;one.b=2:JsonElement;two.c=:null");
    }

    [Fact]
    public async Task Answer_keys_are_read_without_regard_to_case_as_they_are_in_the_backend()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig);
        var prior = FlowCalls.Prior(("one", FlowCalls.Answers(("name", "n"))));

        var result = await Guarded.For(
            FlowCalls.ConfigSubmitAsync(rig, binding, "case-lookup", FlowCalls.Answers(("host", "h")), FlowCalls.ConfigContext(prior: prior)),
            "the case lookup step");

        result.Message.Should().Be("h|n");
    }

    [Fact]
    public async Task The_context_carries_the_flow_the_user_the_type_and_the_pending_instance()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig);
        var pending = Guid.NewGuid();

        var result = await Guarded.For(FlowCalls.ConfigSubmitAsync(rig, binding, "context", context: FlowCalls.ConfigContext("flow-5", pending: pending)), "the context step");

        result.Message.Should().Be($"flow-5|{Fixture}|{FlowCalls.UserId}|{pending}");
    }

    [Fact]
    public async Task An_OAuth_result_reaches_the_step()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig);
        var expires = new DateTimeOffset(2026, 12, 3, 8, 30, 0, TimeSpan.Zero);
        var withRefresh = FlowCalls.ConfigContext(oauth: new OAuthWire("access-1", "refresh-1", expires, "read write"));
        var without = FlowCalls.ConfigContext(oauth: new OAuthWire("access-2", null, expires, "read"));

        var first = await Guarded.For(FlowCalls.ConfigSubmitAsync(rig, binding, "oauth", context: withRefresh), "the oauth step");
        var second = await Guarded.For(FlowCalls.ConfigSubmitAsync(rig, binding, "oauth", context: without), "the oauth step");
        var none = await Guarded.For(FlowCalls.ConfigSubmitAsync(rig, binding, "oauth"), "the oauth step");

        first.Message.Should().Be("access-1|refresh-1|2026-12-03T08:30:00.0000000+00:00|read write");
        second.Message.Should().Be("access-2|no-refresh|2026-12-03T08:30:00.0000000+00:00|read");
        none.Message.Should().Be("no-oauth");
    }

    [Fact]
    public void Every_step_mode_and_end_reason_of_the_sdk_has_a_mirror()
    {
        var modes = Enum.GetValues<ConfigFlowStepMode>();
        var reasons = Enum.GetValues<ConfigFlowEndReason>();

        Enum.GetValues<FlowStepMode>().Should().HaveCount(modes.Length);
        Enum.GetValues<FlowEndReason>().Should().HaveCount(reasons.Length);
        foreach (var mode in modes)
        {
            FlowAnswers.Mode(mode).ToString().Should().Be(mode.ToString());
        }

        foreach (var reason in reasons)
        {
            var mirror = Enum.Parse<FlowEndReason>(reason.ToString());
            FlowAnswers.EndReason(mirror).Should().Be(reason);
        }
    }

    [Fact]
    public void An_sdk_value_without_a_mirror_is_refused_naming_the_value()
    {
        var mode = () => FlowAnswers.Mode((ConfigFlowStepMode)77);
        var reason = () => FlowAnswers.EndReason((FlowEndReason)88);

        mode.Should().Throw<PoolCallException>().Where(exception => exception.Code == PluginCallCodes.ValueNotCarried && exception.Message.Contains("77"));
        reason.Should().Throw<PoolCallException>().Where(exception => exception.Code == PluginCallCodes.ValueNotCarried && exception.Message.Contains("88"));
    }

    [Fact]
    public async Task A_final_config_value_that_json_cannot_write_fails_with_the_key_and_type_and_no_value()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig);

        var act = () => FlowCalls.ConfigSubmitAsync(rig, binding, "bad-final");

        var failure = (await act.Should().ThrowAsync<PoolCallException>()).Which;
        failure.Code.Should().Be(PluginCallCodes.ValueNotCarried);
        failure.Message.Should().Contain("'bad'").And.Contain("System.Func");
        failure.Message.Should().NotContain("fine");
    }

    [Fact]
    public async Task A_step_that_throws_is_answered_as_a_plugin_failure()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig);

        var act = () => FlowCalls.ConfigSubmitAsync(rig, binding, "throw");

        var failure = (await act.Should().ThrowAsync<PoolCallException>()).Which;
        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Contain("InvalidOperationException").And.Contain("step refused");
    }

    [Fact]
    public async Task A_form_step_crosses_with_its_fields_and_options()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig);

        var step = (await Guarded.For(FlowCalls.ConfigSubmitAsync(rig, binding, "show-form"), "the step")).Step!;

        step.Mode.Should().Be(FlowStepMode.Form);
        step.Description.Should().Be("Described");
        step.AllowBack.Should().BeTrue();
        var fields = step.Fields!;
        fields.Select(field => field.Name).Should().Equal("host", "mode", "secret");
        fields[1].Options.Should().Equal(new PluginConfigFieldOption("a", "Alpha"), new PluginConfigFieldOption("b", "Beta"));
        fields[2].Sensitive.Should().BeTrue();
        step.OAuth2.Should().BeNull();
    }

    [Theory]
    [InlineData("show-info", FlowStepMode.InfoMessage)]
    [InlineData("show-polling", FlowStepMode.Polling)]
    [InlineData("show-validate", FlowStepMode.Validate)]
    [InlineData("show-client-value", FlowStepMode.ClientValue)]
    [InlineData("show-oauth2", FlowStepMode.OAuth2)]
    public async Task Every_step_mode_crosses_with_the_members_of_its_mode(string stepId, FlowStepMode mode)
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig);

        var step = (await Guarded.For(FlowCalls.ConfigSubmitAsync(rig, binding, stepId), "the step")).Step!;

        step.Mode.Should().Be(mode);
        step.PollIntervalMs.Should().Be(mode == FlowStepMode.Polling ? 1500 : null);
        step.ClientValueKind.Should().Be(mode == FlowStepMode.ClientValue ? "qr" : null);
        if (mode == FlowStepMode.ClientValue)
        {
            step.ClientValueHints.Should().Equal(new Dictionary<string, string> { ["hint"] = "front" });
        }
        else
        {
            step.ClientValueHints.Should().BeNull();
        }

        step.OAuth2.Should().Match<OAuth2Wire?>(oauth2 => mode == FlowStepMode.OAuth2 ? oauth2 != null : oauth2 == null);
    }

    [Fact]
    public async Task An_OAuth2_definition_crosses_with_absolute_endpoints_scopes_and_parameters()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig);

        var oauth2 = (await Guarded.For(FlowCalls.ConfigSubmitAsync(rig, binding, "show-oauth2"), "the step")).Step!.OAuth2!;

        oauth2.AuthorizationEndpoint.Should().Be("https://login.example/authorize");
        oauth2.TokenEndpoint.Should().Be("https://login.example/token");
        oauth2.ClientId.Should().Be("client-1");
        oauth2.ClientSecret.Should().Be("client-secret-1");
        oauth2.Scopes.Should().Equal("read", "write");
        oauth2.Pkce.Should().BeFalse();
        oauth2.AdditionalAuthParams.Should().Equal(new Dictionary<string, string> { ["prompt"] = "consent" });
    }

    [Fact]
    public async Task A_step_with_a_relative_OAuth2_endpoint_fails_naming_the_member()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig);

        var act = () => FlowCalls.ConfigSubmitAsync(rig, binding, "show-relative");

        var failure = (await act.Should().ThrowAsync<PoolCallException>()).Which;
        failure.Code.Should().Be(PluginCallCodes.ValueNotCarried);
        failure.Message.Should().Contain("TokenEndpoint").And.NotContain("client-secret-1");
    }

    [Fact]
    public async Task A_closed_binding_answers_instance_unknown()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig);
        await rig.CloseScopeAsync(binding);

        var act = () => FlowCalls.ConfigStartAsync(rig, binding);

        (await act.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task A_repair_flow_of_an_instance_that_runs_here_is_read_from_the_factory_that_created_it()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreateRepairInstanceAsync(rig, "alpha");
        var binding = await OpenAsync(rig, Created, instance);

        var start = await Guarded.For(FlowCalls.RepairStartAsync(rig, binding, "created-repair"), "the repair start");
        var submit = await Guarded.For(
            FlowCalls.RepairSubmitAsync(rig, binding, "created-repair", "any", context: FlowCalls.RepairContext(instance)),
            "the repair submit");

        start.Step!.Title.Should().Be("alpha");
        submit.Message.Should().StartWith("alpha:");
    }

    [Fact]
    public async Task Every_step_of_one_repair_flow_reaches_the_same_factory_and_plugin()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreateRepairInstanceAsync(rig, "alpha");
        await CreateRepairInstanceAsync(rig, "beta");
        var binding = await OpenAsync(rig, Created, instance);

        await Guarded.For(FlowCalls.RepairStartAsync(rig, binding, "created-repair"), "the repair start");
        var first = await Guarded.For(FlowCalls.RepairSubmitAsync(rig, binding, "created-repair", "one", context: FlowCalls.RepairContext(instance)), "the first submit");
        var second = await Guarded.For(FlowCalls.RepairSubmitAsync(rig, binding, "created-repair", "two", context: FlowCalls.RepairContext(instance)), "the second submit");

        first.Message.Should().Be("alpha:1");
        second.Message.Should().Be("alpha:2");
    }

    [Fact]
    public async Task A_repair_flow_whose_instance_does_not_run_here_is_read_from_the_type_s_factory()
    {
        await using var rig = await PoolRig.StartAsync();
        var notRunning = Guid.NewGuid();
        var binding = await OpenAsync(rig, Created, notRunning);

        var start = await Guarded.For(FlowCalls.RepairStartAsync(rig, binding, "type-repair"), "the repair start");
        var submit = await Guarded.For(
            FlowCalls.RepairSubmitAsync(rig, binding, "type-repair", "any", context: FlowCalls.RepairContext(notRunning)),
            "the repair submit");

        start.Step!.Id.Should().Be("type-start");
        submit.Message.Should().Be("type");
    }

    [Fact]
    public async Task A_repair_flow_of_a_disposed_instance_is_read_from_the_type_s_factory()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreateRepairInstanceAsync(rig, "alpha");
        await Guarded.For(rig.DisposeInstanceAsync(instance), "the dispose");
        var binding = await OpenAsync(rig, Created, instance);

        var start = await Guarded.For(FlowCalls.RepairStartAsync(rig, binding, "type-repair"), "the repair start");

        start.Step!.Id.Should().Be("type-start");
    }

    [Fact]
    public async Task A_repair_flow_of_a_stopped_instance_is_read_from_the_type_s_factory()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreateRepairInstanceAsync(rig, "alpha");
        await Guarded.For(rig.StopInstanceAsync(instance), "the stop");
        var binding = await OpenAsync(rig, Created, instance);

        var start = await Guarded.For(FlowCalls.RepairStartAsync(rig, binding, "type-repair"), "the repair start");

        start.Step!.Id.Should().Be("type-start");
    }

    [Fact]
    public async Task A_repair_flow_of_an_instance_whose_factory_publishes_none_is_read_from_the_type_s_factory()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreateRepairInstanceAsync(rig, "alpha", ("repair-flows", "none"));
        var binding = await OpenAsync(rig, Created, instance);

        var start = await Guarded.For(FlowCalls.RepairStartAsync(rig, binding, "type-repair"), "the repair start");
        var submit = await Guarded.For(
            FlowCalls.RepairSubmitAsync(rig, binding, "type-repair", "any", context: FlowCalls.RepairContext(instance)),
            "the repair submit");

        start.Step!.Id.Should().Be("type-start");
        submit.Message.Should().Be("type");
    }

    [Fact]
    public async Task A_repair_flow_that_names_an_instance_of_another_plugin_type_is_read_from_the_type_s_factory()
    {
        await using var rig = await PoolRig.StartAsync();
        var instance = await CreateRepairInstanceAsync(rig, "alpha");
        var binding = await OpenAsync(rig, Fixture, instance);

        var start = await Guarded.For(FlowCalls.RepairStartAsync(rig, binding, "fixture-repair"), "the repair start");
        var submit = await Guarded.For(
            FlowCalls.RepairSubmitAsync(rig, binding, "fixture-repair", "context", context: FlowCalls.RepairContext(instance)),
            "the repair submit");

        start.Step!.Id.Should().Be("repair-start");
        submit.Message.Should().Contain($"|{instance}|");
    }

    [Fact]
    public async Task A_repair_submit_whose_context_names_another_instance_than_the_binding_subject_answers_instance_unknown()
    {
        await using var rig = await PoolRig.StartAsync();
        var binding = await OpenAsync(rig, Created, Guid.NewGuid());

        var submit = () => FlowCalls.RepairSubmitAsync(rig, binding, "type-repair", "any", context: FlowCalls.RepairContext(Guid.NewGuid()));

        (await submit.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
    }

    [Fact]
    public async Task A_host_call_refused_inside_a_repair_step_of_the_instance_reaches_the_caller_and_the_step_is_not_run_again()
    {
        var asked = 0;
        await using var rig = await PoolRig.StartAsync(beforeStart: started => started.Pair.A.Handle(
            SceneTargets.List,
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.SceneListResponse,
            (_, _, _) =>
            {
                Interlocked.Increment(ref asked);
                throw new PoolCallException(PluginCallCodes.InstanceUnknown, "The binding of the call is not open at its home.");
            }));
        var instance = await CreateRepairInstanceAsync(rig, "alpha");
        var binding = Guid.NewGuid();
        await rig.OpenScopeAsync(binding, pluginTypeId: Created, subjectId: instance, facades: ["scenes"]);

        var submit = () => FlowCalls.RepairSubmitAsync(rig, binding, "created-repair", "host-call", context: FlowCalls.RepairContext(instance));

        var failure = (await submit.Should().ThrowAsync<PoolCallException>()).Which;
        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().Contain(PluginCallCodes.InstanceUnknown);
        Volatile.Read(ref asked).Should().Be(1);
    }

    private static async Task<Guid> CreateRepairInstanceAsync(PoolRig rig, string value, params (string Key, string Value)[] more)
    {
        var instance = Guid.NewGuid();
        var request = rig.CreateRequest(instance, null, [("repair-value", value), .. more]);
        await Guarded.For(rig.CreateAsync(request with { Grant = request.Grant with { PluginTypeId = Created } }), "the create");
        await Guarded.For(rig.StartInstanceAsync(instance), "the start");
        return instance;
    }

    private static async Task<Guid> OpenAsync(PoolRig rig, string pluginTypeId = Fixture, Guid? subjectId = null)
    {
        var binding = Guid.NewGuid();
        await rig.OpenScopeAsync(binding, pluginTypeId: pluginTypeId, subjectId: subjectId);
        return binding;
    }
}
