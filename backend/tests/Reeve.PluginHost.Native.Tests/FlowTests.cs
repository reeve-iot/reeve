using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class FlowTests(NativeBuild build) : BehaviourTests(build)
{
    private static readonly Guid User = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid Issue = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private static readonly string[] DeviceReports =
        ["device.discovered", "device.state", "device.capabilities", "device.availability", "device.event", "device.removed"];

    private static readonly OAuthWire Tokens = new("access", "refresh", new DateTimeOffset(2001, 2, 3, 4, 5, 6, TimeSpan.Zero), "read write");

    private static readonly Dictionary<string, JsonElement> Answers = Values("""
        { "Host": "192.0.2.7", "empty": "", "none": null, "count": 3, "ratio": 2.5, "large": 9007199254740993, "on": true, "list": [1, null], "tree": { "b": 1, "a": "ü" } }
        """);

    [Fact]
    public async Task A_config_flow_starts_with_its_first_step() =>
        (await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync(Side.InstanceId);
            await ConfigStartAsync(plugin);
        })).Should().Contain(line => line.StartsWith("answer plugin.config.start") && line.Contains("\"allowBack\":true") && line.Contains("Second"));

    [Theory]
    [InlineData("form", "\"sensitive\":true")]
    [InlineData("info", "日本 <b>")]
    [InlineData("polling", "\"pollIntervalMs\":1500")]
    [InlineData("validate", "\"mode\":\"Validate\"")]
    [InlineData("client", "\"clientValueHints\":{\"formats\":\"qr\"}")]
    [InlineData("oauth", "\"pkce\":false")]
    [InlineData("oauth-relative", PluginCallCodes.ValueNotCarried)]
    [InlineData("unknown", PluginCallCodes.PluginArgumentInvalid)]
    public async Task The_next_step_is_passed_on(string step, string expected) =>
        (await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync(Side.InstanceId);
            await ConfigSubmitAsync(plugin, "next", Values($$"""{ "step": "{{step}}" }"""));
        })).Should().Contain(line => line.Contains(expected));

    [Theory]
    [InlineData("values", "\"none\":null")]
    [InlineData("empty", "\"finalConfig\":{}")]
    [InlineData("retry", "Try again")]
    [InlineData("error", "Not possible")]
    [InlineData("poll", "\"intervalMs\":250")]
    [InlineData("log", "log Information In a step")]
    [InlineData("argument", PluginCallCodes.PluginArgumentInvalid)]
    [InlineData("unsupported", PluginCallCodes.PluginNotSupported)]
    [InlineData("boom", "InvalidOperationException: There is no step boom.")]
    public async Task The_answers_to_a_step_lead_to_the_same_result(string step, string expected) =>
        (await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync(Side.InstanceId);
            await ConfigSubmitAsync(plugin, step, []);
        })).Should().Contain(line => line.Contains(expected));

    [Fact]
    public async Task A_step_is_given_all_the_host_knows_about_the_flow() =>
        (await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync(Side.InstanceId);
            await ConfigSubmitAsync(plugin, "echo", Answers, Tokens, Side.InstanceId);
            await ConfigSubmitAsync(plugin, "echo", Answers, Tokens with { RefreshToken = null });
            await ConfigSubmitAsync(plugin, "echo", []);
        })).Should().Contain(line => line.Contains("\"accessToken\":\"access\"") && line.Contains("pendingPluginInstanceId") && line.Contains("9007199254740993"));

    [Fact]
    public Task A_step_that_is_given_up_ends() =>
        SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync(Side.InstanceId);
            using var giveUp = new CancellationTokenSource();
            var waiting = ConfigSubmitAsync(plugin, "wait", [], cancellationToken: giveUp.Token);
            await giveUp.CancelAsync();
            await waiting;
            await ConfigSubmitAsync(plugin, "retry", []);
        });

    [Theory]
    [InlineData(FlowEndReason.Aborted)]
    [InlineData(FlowEndReason.TimedOut)]
    [InlineData(FlowEndReason.Expired)]
    [InlineData(FlowEndReason.Failed)]
    public async Task The_end_of_a_config_flow_is_told(FlowEndReason reason) =>
        (await SameAsync(async plugin =>
        {
            await plugin.OpenScopeAsync(Side.InstanceId);
            await ConfigEndedAsync(plugin, "flow-1", reason);
            await ConfigEndedAsync(plugin, "fail", reason);
        })).Should().Contain(line => line.StartsWith("failure") && line.Contains($"Ended fail: {reason}"));

    [Fact]
    public async Task A_plugin_may_leave_out_the_end_of_a_config_flow()
    {
        await using var plugin = await StartNativeAsync(leftOut: "config_flow.ended");
        await plugin.OpenScopeAsync(Side.InstanceId);

        await ConfigEndedAsync(plugin, "fail", FlowEndReason.Aborted);

        plugin.Lines[^1].Should().Be("answer plugin.config.ended {}");
    }

    [Theory]
    [InlineData("notify.outputs")]
    [InlineData("notify.send")]
    [InlineData("notify.test")]
    public async Task The_end_of_a_flow_has_no_outputs_to_notify(string operation)
    {
        await using var plugin = await StartNativeAsync();
        await plugin.OpenScopeAsync(Side.InstanceId);

        await ConfigEndedAsync(plugin, operation, FlowEndReason.Aborted);

        plugin.Lines[^1].Should().StartWith("failure plugin.config.ended").And.Contain("SERVICE_UNAVAILABLE").And.Contain("'notify'");
    }

    [Fact]
    public async Task A_plugin_without_flows_says_so_like_any_other()
    {
        var declared = TwinSide.Description;
        await using var plugin = await StartNativeAsync(
            declared with { Factory = declared.Factory! with { SupportsConfigFlow = false } }, "config_flow.,repair_flow.,repairFlowIds");
        await plugin.OpenScopeAsync(Side.InstanceId);

        await ConfigStartAsync(plugin);
        await ConfigSubmitAsync(plugin, "retry", []);
        await ConfigEndedAsync(plugin, "flow-1", FlowEndReason.Aborted);
        await RepairStartAsync(plugin, "reconnect");

        plugin.Lines.Where(line => line.StartsWith("failure")).Should().Equal(
            "failure plugin.config.start capability_missing: The plugin type suite has no config flow. []",
            "failure plugin.config.submit capability_missing: The plugin type suite has no config flow. []",
            "failure plugin.config.ended capability_missing: The plugin type suite has no config flow. []",
            "failure plugin.repair.start capability_missing: The plugin type suite publishes no repair flows. []");
    }

    [Theory]
    [InlineData("nothing", "INVALID_JSON")]
    [InlineData("unknown-kind", "INVALID_JSON")]
    [InlineData("next-without-step", "without 'step'")]
    public async Task An_answer_that_is_not_complete_fails_with_its_reason(string step, string expected)
    {
        await using var plugin = await StartNativeAsync();
        await plugin.OpenScopeAsync(Side.InstanceId);

        await ConfigSubmitAsync(plugin, step, []);

        plugin.Lines[^1].Should().StartWith("failure plugin.config.submit " + PluginCallCodes.PluginFailed).And.Contain(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_repair_flow_runs_with_and_without_its_instance(bool running)
    {
        var lines = await SameAsync(async plugin =>
        {
            if (running)
            {
                await plugin.StartAsync();
            }

            await plugin.OpenScopeAsync(Side.InstanceId);
            foreach (var flow in (string[])["reconnect", "broken", "unknown"])
            {
                await RepairStartAsync(plugin, flow);
            }

            foreach (var step in (string[])["report", .. DeviceReports, "echo", "log", "argument", "unsupported", "boom"])
            {
                await RepairSubmitAsync(plugin, "reconnect", step);
            }

            await RepairSubmitAsync(plugin, "unknown", "echo");
        });

        lines.Should().Contain(line => line.Contains(PluginCallCodes.FlowUnknown));
        lines.Count(line => line.StartsWith("answer plugin.repair.submit") && line.Contains("Reported")).Should().Be(1 + DeviceReports.Length);
        lines.Count(line => line.StartsWith($"host {BaselineTargets.DeviceEvent}")).Should().BeGreaterThanOrEqualTo(1 + DeviceReports.Length);
        lines.Should().Contain(line => line.StartsWith("failure plugin.repair.start") && line.Contains(running ? "handler_failed" : "The repair cannot start."));
        lines.Should().Contain(line => line.StartsWith("answer plugin.repair.submit") && line.Contains(Issue.ToString()));
    }

    [Fact]
    public async Task A_repair_step_is_asked_for_the_instance_while_it_runs()
    {
        await using var plugin = await StartNativeAsync();
        await plugin.OpenScopeAsync(Side.InstanceId);

        await RepairSubmitAsync(plugin, "reconnect", "whose");
        await plugin.StartAsync();
        await RepairSubmitAsync(plugin, "reconnect", "whose");
        await plugin.StopAsync();
        await plugin.DisposeInstanceAsync();
        await RepairSubmitAsync(plugin, "reconnect", "whose");

        plugin.Lines.Where(line => line.StartsWith("answer plugin.repair.submit")).Select(line => line.Contains("\"instance\"")).Should().Equal(false, true, false);
    }

    [Fact]
    public async Task Of_the_plugin_type_only_a_repair_flow_can_report_for_a_device()
    {
        await using var plugin = await StartNativeAsync();
        await plugin.OpenScopeAsync(Side.InstanceId);

        foreach (var report in DeviceReports)
        {
            await ConfigSubmitAsync(plugin, report, []);

            plugin.Lines[^1].Should().StartWith("failure plugin.config.submit").And.Contain("WRONG_SCOPE")
                .And.Contain($"The operation {report} needs an instance. Without one only a repair flow can use it.");
        }

        plugin.Lines.Should().NotContain(line => line.StartsWith("host "));
    }

    [Fact]
    public async Task A_repair_step_goes_to_the_process_that_runs_the_instance()
    {
        var lines = await SameAsync(async (flows, instances) =>
        {
            flows.InstancesOn = instances;
            await instances.StartAsync();
            await flows.OpenScopeAsync(Side.InstanceId);
            await RepairStartAsync(flows, "reconnect");
            await RepairSubmitAsync(flows, "reconnect", "report");
            await RepairSubmitAsync(flows, "reconnect", "echo");
            await RepairSubmitAsync(flows, "reconnect", "boom");
            await instances.StopAsync();
            await instances.DisposeInstanceAsync();
            await RepairSubmitAsync(flows, "reconnect", "log");
        });

        var second = lines.ToList().IndexOf("the second process");
        lines.Take(second).Should().Contain("log Information In a step").And.NotContain(line => IsReport(line));
        lines.Skip(second).Count(IsReport).Should().Be(2);
    }

    [Fact]
    public async Task The_actions_of_an_instance_start_and_answer_like_any_other()
    {
        var lines = await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await plugin.OpenScopeAsync(Side.InstanceId);
            foreach (var action in (string[])["pair", "scan", "unknown"])
            {
                await ActionStartAsync(plugin, action);
            }

            foreach (var step in (string[])["echo", "report", "log", "argument", "unsupported", "boom"])
            {
                await ActionSubmitAsync(plugin, "pair", step);
            }

            await ActionSubmitAsync(plugin, "unknown", "echo");
        });

        lines.Should().Contain(line => line.StartsWith("answer plugin.start") && line.Contains("\"requiredClientCapability\":\"camera\""));
        lines.Should().Contain(line => line.StartsWith("answer plugin.action.submit") && line.Contains("\"actionId\":\"pair\""));
        lines.Count(line => line.Contains(PluginCallCodes.FlowUnknown)).Should().Be(2);
    }

    [Theory]
    [InlineData(FlowEndReason.Aborted)]
    [InlineData(FlowEndReason.TimedOut)]
    [InlineData(FlowEndReason.Expired)]
    [InlineData(FlowEndReason.Failed)]
    public async Task The_end_of_an_action_is_told(FlowEndReason reason) =>
        (await SameAsync(async plugin =>
        {
            await plugin.StartAsync();
            await ActionEndedAsync(plugin, "pair", "flow-1", reason);
            await ActionEndedAsync(plugin, "pair", "fail", reason);
            await ActionEndedAsync(plugin, "unknown", "fail", reason);
        })).Where(line => line.StartsWith("failure")).Should().ContainSingle().Which.Should().Contain($"Ended fail: {reason}");

    [Fact]
    public async Task A_plugin_may_leave_out_the_end_of_an_action()
    {
        await using var plugin = await StartNativeAsync(leftOut: "action_flow.ended");
        await plugin.StartAsync();

        await ActionEndedAsync(plugin, "pair", "fail", FlowEndReason.Aborted);

        plugin.Lines[^1].Should().Be("answer plugin.action.ended {}");
    }

    [Fact]
    public async Task A_plugin_without_actions_says_so_like_any_other()
    {
        await using var plugin = await StartNativeAsync(leftOut: "action_flow.");
        await plugin.StartAsync();
        await plugin.OpenScopeAsync(Side.InstanceId);

        await ActionStartAsync(plugin, "pair");
        await ActionSubmitAsync(plugin, "pair", "retry");
        await ActionEndedAsync(plugin, "pair", "fail", FlowEndReason.Aborted);

        var id = Side.InstanceId.ToString("N");
        plugin.Lines.Should().Contain(line => line.StartsWith("answer plugin.start") && line.Contains("\"actions\":null"));
        plugin.Lines.Where(line => line.StartsWith("failure")).Should().Equal(
            $"failure plugin.action.start capability_missing: The instance {id} does not have the capability this call needs. []",
            $"failure plugin.action.submit capability_missing: The instance {id} has no action flows. []");
        plugin.Lines[^1].Should().Be("answer plugin.action.ended {}");
    }

    [Fact]
    public async Task A_step_has_the_rights_of_its_flow_and_not_those_of_the_instance() =>
        (await SameAsync(async plugin =>
        {
            plugin.Permissions = ["devices.read"];
            await plugin.StartAsync();
            plugin.Permissions = ["scenes.read"];
            await plugin.OpenScopeAsync(Side.InstanceId);
            await ActionSubmitAsync(plugin, "pair", "rights");
            await RepairSubmitAsync(plugin, "reconnect", "rights");
            await ConfigSubmitAsync(plugin, "rights", []);
        })).Count(line => line.StartsWith("answer") && line.Contains("scenes.read")).Should().Be(3);

    [Fact]
    public async Task The_host_of_a_step_ends_with_its_reply()
    {
        await using var plugin = await StartNativeAsync();
        await plugin.StartAsync();
        await plugin.OpenScopeAsync(Side.InstanceId);

        await ActionSubmitAsync(plugin, "pair", "keep-host");
        await ActionSubmitAsync(plugin, "pair", "use-kept-host");

        plugin.Lines[^1].Should().Contain("cancelled").And.NotContain("\\\"cancelled\\\":0").And.Contain("INVALID_STATE");
    }

    [Fact]
    public async Task An_action_goes_to_the_process_that_runs_the_instance()
    {
        var lines = await SameAsync(async (flows, instances) =>
        {
            flows.InstancesOn = instances;
            await instances.StartAsync();
            await flows.OpenScopeAsync(Side.InstanceId);
            await ActionSubmitAsync(flows, "pair", "report");
            await ActionSubmitAsync(flows, "pair", "echo");
            await ActionSubmitAsync(flows, "pair", "boom");
            await instances.StopAsync();
            await instances.DisposeInstanceAsync();
            await ActionSubmitAsync(flows, "pair", "report");
        });

        var second = lines.ToList().IndexOf("the second process");
        lines.Take(second).Should().NotContain(line => IsReport(line)).And.Contain(line => line.Contains(PluginCallCodes.InstanceUnknown));
        lines.Skip(second).Count(IsReport).Should().Be(2);
    }

    [Theory]
    [InlineData(null, "\"context\":null")]
    [InlineData("client", "\"clientId\":\"client\"")]
    public async Task What_refreshes_the_tokens_is_known_while_the_instance_runs(string? client, string expected)
    {
        var lines = await SameAsync(async plugin =>
        {
            await plugin.CreateAsync(client is null ? [] : [("oauth", client)]);
            await RefreshContextAsync(plugin);
            await plugin.StartInstanceAsync();
            await RefreshContextAsync(plugin);
            await plugin.StopAsync();
            await RefreshContextAsync(plugin);
        });

        lines.Should().Contain(line => line.Contains(expected));
        lines.Count(line => line.StartsWith("answer") && line.Contains("client")).Should().Be(client == "client" ? 1 : 0);
    }

    [Fact]
    public async Task An_instance_whose_refresh_context_fails_is_stopped_again()
    {
        await using var plugin = await StartNativeAsync();

        await plugin.StartAsync(("oauth", "fail"));

        plugin.Lines[^2].Should().Match("host *\"online\":false*");
        plugin.Lines[^1].Should().StartWith("failure plugin.start").And.Contain("The client is unknown.");
    }

    private static bool IsReport(string line) => line.StartsWith("host ") && line.Contains("\"online\":false");

    private static Task ConfigStartAsync(Side plugin) =>
        plugin.CallAsync(FlowTargets.ConfigStart, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolPluginJson.Default.FlowStepAnswer);

    private static Task ConfigSubmitAsync(
        Side plugin, string step, Dictionary<string, JsonElement> answers, OAuthWire? tokens = null, Guid? pending = null, CancellationToken cancellationToken = default) =>
        plugin.CallAsync(
            FlowTargets.ConfigSubmit,
            new ConfigSubmitRequest(step, answers, new ConfigFlowContextWire("flow-1", User, Prior(), tokens, pending)),
            PoolPluginJson.Default.ConfigSubmitRequest,
            PoolPluginJson.Default.FlowResultWire,
            cancellationToken);

    private static Task ConfigEndedAsync(Side plugin, string flow, FlowEndReason reason) =>
        plugin.CallAsync(FlowTargets.ConfigEnded, new FlowEndedRequest(flow, reason), PoolPluginJson.Default.FlowEndedRequest, PoolProtocolJson.Default.PoolEmpty);

    private static Task RepairStartAsync(Side plugin, string flow) =>
        plugin.CallAsync(FlowTargets.RepairStart, new RepairStartRequest(flow), PoolPluginJson.Default.RepairStartRequest, PoolPluginJson.Default.FlowStepAnswer);

    private static Task RepairSubmitAsync(Side plugin, string flow, string step) =>
        plugin.CallAsync(
            FlowTargets.RepairSubmit,
            new RepairSubmitRequest(flow, step, Answers, new RepairFlowContextWire("flow-1", User, Side.InstanceId, Issue, Prior())),
            PoolPluginJson.Default.RepairSubmitRequest,
            PoolPluginJson.Default.FlowResultWire);

    private static Task ActionStartAsync(Side plugin, string action) =>
        plugin.CallAsync(FlowTargets.ActionStart, new ActionStartRequest(Side.InstanceId, action), PoolPluginJson.Default.ActionStartRequest, PoolPluginJson.Default.FlowStepAnswer);

    private static Task ActionSubmitAsync(Side plugin, string action, string step) =>
        plugin.CallAsync(
            FlowTargets.ActionSubmit,
            new ActionSubmitRequest(Side.InstanceId, action, step, Answers, new ActionContextWire("flow-1", User, Prior())),
            PoolPluginJson.Default.ActionSubmitRequest,
            PoolPluginJson.Default.FlowResultWire);

    private static Task ActionEndedAsync(Side plugin, string action, string flow, FlowEndReason reason) =>
        plugin.CallAsync(FlowTargets.ActionEnded, new ActionEndedRequest(Side.InstanceId, action, flow, reason), PoolPluginJson.Default.ActionEndedRequest, PoolProtocolJson.Default.PoolEmpty);

    private static Task RefreshContextAsync(Side plugin) =>
        plugin.CallAsync(OAuthTargets.RefreshContextRead, new InstanceRef(Side.InstanceId), PoolPluginJson.Default.InstanceRef, PoolPluginJson.Default.OAuthRefreshContextAnswer);

    private static Dictionary<string, IReadOnlyDictionary<string, JsonElement>> Prior() => new()
    {
        ["form"] = Values("""{ "host": "192.0.2.1", "none": null }"""),
        ["__options_flow_prior__"] = Values("""{ "key": "***REDACTED***" }"""),
    };

    private static Dictionary<string, JsonElement> Values(string json) =>
        JsonElement.Parse(json).EnumerateObject().ToDictionary(member => member.Name, member => member.Value);
}
