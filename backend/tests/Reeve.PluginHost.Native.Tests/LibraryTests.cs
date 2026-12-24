using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginNative;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class LibraryTests(NativeBuild build) : BehaviourTests(build)
{
    [Theory]
    [InlineData("unknown-operation", NativeStatus.Failed, NativeErrorCodes.OperationUnknown)]
    [InlineData("not-json", NativeStatus.InvalidJson, NativeErrorCodes.InvalidJson)]
    [InlineData("missing-member", NativeStatus.InvalidJson, NativeErrorCodes.InvalidJson)]
    [InlineData("not-utf8", NativeStatus.InvalidArgument, NativeErrorCodes.InvalidArgument)]
    [InlineData("null-operation", NativeStatus.InvalidArgument, NativeErrorCodes.InvalidArgument)]
    [InlineData("large-request", NativeStatus.Failed, NativeErrorCodes.InvalidArgument)]
    [InlineData("null-host", NativeStatus.InvalidArgument, NativeErrorCodes.InvalidArgument)]
    public async Task A_wrong_call_returns_its_status_and_leaves_the_reason(string rule, int status, string code)
    {
        await using var plugin = await StartedAsync();

        var result = await RuleAsync(plugin, rule);

        result.GetProperty("status").GetInt32().Should().Be(status);
        result.GetProperty("error").GetString().Should().Be(code);
    }

    [Fact]
    public async Task The_host_of_a_call_ends_with_its_reply()
    {
        await using var plugin = await StartedAsync();
        await RuleAsync(plugin, "keep-host");

        var result = await RuleAsync(plugin, "use-kept-host");

        result.GetProperty("call").GetProperty("status").GetInt32().Should().Be(NativeStatus.InvalidState);
        result.GetProperty("cancelled").GetInt32().Should().Be(NativeStatus.InvalidState);
    }

    [Fact]
    public async Task A_second_answer_is_ignored_and_logged_once()
    {
        await using var plugin = await StartedAsync();

        (await plugin.HttpAsync("/rules/answer-twice"))!.Status.Should().Be(201);
        await plugin.HttpAsync("/rules/answer-twice");

        await plugin.EndAsync();
        plugin.Host.LibraryLog.Lines.Where(line => line.Contains("a second time")).Should().ContainSingle();
    }

    [Fact]
    public async Task A_log_line_of_any_length_does_not_end_the_plugin()
    {
        await using var plugin = await StartedAsync();

        await RuleAsync(plugin, "large-log");

        plugin.Lines.Should().Contain(line => line.StartsWith("log Information xüxü"));
        (await RuleAsync(plugin, "sdk-version")).GetString().Should().NotBeEmpty();
    }

    [Fact]
    public async Task An_answer_may_be_left_out()
    {
        await using var plugin = await StartedAsync();

        (await RuleAsync(plugin, "ignored-response")).GetInt32().Should().Be(NativeStatus.Ok);
    }

    [Fact]
    public async Task A_call_without_waiting_reports_its_end()
    {
        await using var plugin = await StartedAsync();

        (await RuleAsync(plugin, "async")).TryGetProperty("answer", out _).Should().BeTrue();
        (await RuleAsync(plugin, "async-failure")).GetProperty("error").GetString().Should().Be(NativeErrorCodes.InvalidJson);
    }

    [Fact]
    public async Task The_version_of_the_sdk_is_the_one_the_library_was_built_with()
    {
        await using var plugin = await StartedAsync();

        (await RuleAsync(plugin, "sdk-version")).GetString().Should().MatchRegex(@"^\d+\.\d+\.\d+");
    }

    [Fact]
    public async Task The_host_of_an_instance_tells_that_the_instance_is_being_stopped()
    {
        await using var plugin = await StartNativeAsync();
        await plugin.StartAsync(("stop", "log"));

        await plugin.StopAsync();

        plugin.Lines.Should().Contain("log Information Stopping: true");
    }

    [Fact]
    public async Task An_instance_the_plugin_refuses_is_not_made()
    {
        await using var plugin = await StartNativeAsync();

        await plugin.CreateAsync(("create", "fail"));

        plugin.Lines.Should().Contain(line => line.StartsWith("failure") && line.Contains("The plugin made no instance: it returned -4."));
    }

    [Fact]
    public async Task The_program_ends_when_the_host_ends_it()
    {
        await using var plugin = await StartedAsync();

        (await plugin.EndAsync()).Should().Be("The plugin's process ended with exit code 0.");
    }

    [Fact]
    public async Task A_crash_ends_the_call_and_names_the_signal_as_the_end_of_the_instance()
    {
        await using var plugin = await StartedAsync();
        var ended = plugin.EndOfInstanceAsync();

        await plugin.HttpAsync("/rules/abort");

        plugin.Lines.Should().Contain(line => line.StartsWith("failure") && line.Contains(PoolCallCodes.SessionEnded));
        (await ended.WaitAsync(TimeSpan.FromSeconds(60))).Message.Should().StartWith("The plugin's process was ended by the signal SIGABRT.");
    }

    [Fact]
    public async Task A_program_in_the_package_of_another_plugin_is_refused()
    {
        var refused = () => StartNativeAsync(TwinSide.Description with { PluginTypeId = "other" });

        await refused.Should().ThrowAsync<Exception>().WithMessage("*'suite'*'other'*");
    }

    [Fact]
    public async Task A_config_flow_that_is_declared_but_not_answered_is_refused()
    {
        var refused = () => StartNativeAsync(leftOut: "config_flow.submit");

        await refused.Should().ThrowAsync<Exception>().WithMessage("*config flow*config_flow.*");
    }

    [Fact]
    public async Task Repair_flows_that_are_named_but_not_answered_are_refused()
    {
        var refused = () => StartNativeAsync(leftOut: "repair_flow.");

        await refused.Should().ThrowAsync<Exception>().WithMessage("*repair flows*repair_flow.start*");
    }

    [Theory]
    [InlineData("action_flow.submit")]
    [InlineData("menu.get")]
    public async Task Actions_without_the_menu_or_their_steps_are_refused(string leftOut)
    {
        var refused = () => StartNativeAsync(leftOut: leftOut);

        await refused.Should().ThrowAsync<Exception>().WithMessage($"*actions*{leftOut}*");
    }

    [Fact]
    public async Task Repair_flows_that_are_answered_but_not_named_are_refused()
    {
        var refused = () => StartNativeAsync(leftOut: "repairFlowIds");

        await refused.Should().ThrowAsync<Exception>().WithMessage("*repair_flow.start*repairFlowIds*");
    }

    [Theory]
    [InlineData("discoveryProviderType", "discovery.scan")]
    [InlineData("onboardingKind", "onboarding.context")]
    [InlineData("onboardingDisplayName", "onboarding.context")]
    public async Task An_operation_without_its_facts_is_refused(string fact, string operation)
    {
        var refused = () => StartNativeAsync(leftOut: fact);

        await refused.Should().ThrowAsync<Exception>().WithMessage($"*{operation}*{fact}*");
    }

    [Theory]
    [InlineData("camera.session_open")]
    [InlineData("camera.session_signal")]
    [InlineData("camera.session_close")]
    [InlineData("drain.capture")]
    [InlineData("drain.restore")]
    [InlineData("onboarding.context")]
    [InlineData("onboarding.complete")]
    [InlineData("notification.send")]
    [InlineData("notification.test")]
    public async Task Operations_that_belong_together_are_answered_together(string leftOut)
    {
        var refused = () => StartNativeAsync(leftOut: leftOut);

        await refused.Should().ThrowAsync<Exception>().WithMessage($"*{leftOut}*");
    }

    [Fact]
    public async Task A_plugin_that_answers_no_feed_cannot_subscribe_to_it()
    {
        await using var plugin = await StartNativeAsync(leftOut: "feed.event");
        plugin.Facades = [HostFacades.DevicesRead];
        await plugin.StartAsync();

        var answer = await plugin.HostAsync("devices.feed.subscribe", """{"feed":"State"}""");

        answer!.Body.Should().Contain("INVALID_OPERATION").And.Contain("feed.event");
    }

    [Fact]
    public void Every_operation_of_the_contract_is_served()
    {
        var served = new OperationRegistry(OperationGroups.All).Names;

        NativeOperations.All.Select(operation => operation.Name).Except(served).Should().BeEquivalentTo(OperationsToCome.Names);
    }

    private static async Task<JsonElement> RuleAsync(Side plugin, string rule) =>
        JsonElement.Parse((await plugin.HttpAsync("/rules/" + rule))!.Body!);

    private async Task<NativeSide> StartedAsync()
    {
        var plugin = await StartNativeAsync();
        await plugin.StartAsync();
        return plugin;
    }
}
