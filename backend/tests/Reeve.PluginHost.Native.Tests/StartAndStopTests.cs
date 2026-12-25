using AwesomeAssertions;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginNative;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class StartAndStopTests
{
    private readonly ScriptedPlugin scripted = new([]);
    private readonly NativePlugin plugin;

    public StartAndStopTests() => plugin = scripted.Create();

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("7")]
    public async Task An_answer_that_is_no_object_fails_the_start_and_the_stop(string answer)
    {
        var starting = plugin.StartAsync(CancellationToken.None);
        (await scripted.NextAsync("start")).Answer(answer);
        (await starting.Awaiting(static start => start).Should().ThrowAsync<NativeFailure>()).Which.Error.Code.Should().Be(NativeErrorCodes.InvalidJson);

        var stopping = plugin.StopAsync(CancellationToken.None);
        (await scripted.NextAsync("stop")).Answer(answer);
        (await stopping.Awaiting(static stop => stop).Should().ThrowAsync<NativeFailure>()).Which.Error.Code.Should().Be(NativeErrorCodes.InvalidJson);
    }

    [Fact]
    public async Task A_plugin_is_stopped_once_its_start_has_been_answered()
    {
        var starting = plugin.StartAsync(CancellationToken.None);
        var start = await scripted.NextAsync("start");

        var stopping = plugin.StopAsync(CancellationToken.None);
        NativeHost.Of(plugin.Host.Handle).IsGivenUp.Should().BeTrue();
        stopping.IsCompleted.Should().BeFalse();
        scripted.Unread.Should().Be(0);
        start.Answer();
        (await scripted.NextAsync("stop")).Answer();

        await starting.WaitAsync(ScriptedPlugin.HangGuard);
        await stopping.WaitAsync(ScriptedPlugin.HangGuard);
    }

    [Fact]
    public async Task A_plugin_whose_start_failed_is_not_stopped()
    {
        var starting = plugin.StartAsync(CancellationToken.None);
        var start = await scripted.NextAsync("start");
        var stopping = plugin.StopAsync(CancellationToken.None);

        start.Fail("no such device");

        await starting.Awaiting(static start => start).Should().ThrowAsync<NativeFailure>();
        await stopping.WaitAsync(ScriptedPlugin.HangGuard);
        await DisposeAsync();
    }

    [Theory]
    [InlineData(NativeErrorCodes.Failed, "no such device")]
    [InlineData("OUT_OF_PAPER", "OUT_OF_PAPER: no such device")]
    public async Task The_failure_of_a_start_reads_as_its_message_after_a_code_that_says_more_than_failed(string code, string expected)
    {
        var starting = plugin.StartAsync(CancellationToken.None);
        (await scripted.NextAsync("start")).Fail("no such device", code);

        var failure = (await starting.Awaiting(static start => start).Should().ThrowAsync<NativeFailure>()).Which;

        PluginFailures.ToCallException(failure).Message.Should().Be(expected);
        PluginFailures.ToCommandException(failure).Data[PluginCallData.ExceptionType].Should().Be(code);
        await DisposeAsync();
    }

    [Fact]
    public async Task A_plugin_that_was_never_started_is_not_stopped()
    {
        await plugin.StopAsync(CancellationToken.None).WaitAsync(ScriptedPlugin.HangGuard);
        await DisposeAsync();
    }

    [Fact]
    public async Task A_second_stop_does_not_reach_the_plugin()
    {
        var starting = plugin.StartAsync(CancellationToken.None);
        (await scripted.NextAsync("start")).Answer();
        await starting;
        var stopping = plugin.StopAsync(CancellationToken.None);
        (await scripted.NextAsync("stop")).Answer();
        await stopping;

        await plugin.StopAsync(CancellationToken.None).WaitAsync(ScriptedPlugin.HangGuard);
        await DisposeAsync();
    }

    [Fact]
    public async Task A_stop_that_is_given_up_before_the_start_ended_is_made_up_for_at_the_end()
    {
        using var patience = new CancellationTokenSource();
        var starting = plugin.StartAsync(CancellationToken.None);
        var start = await scripted.NextAsync("start");
        var stopping = plugin.StopAsync(patience.Token);
        await patience.CancelAsync();
        await stopping.Awaiting(static stop => stop).Should().ThrowAsync<OperationCanceledException>();
        start.Answer();
        await starting;

        var disposing = plugin.DisposeAsync().AsTask();
        (await scripted.NextAsync("stop")).Answer();

        await scripted.NextAsync("destroy");
        await disposing.WaitAsync(ScriptedPlugin.HangGuard);
    }

    private async Task DisposeAsync()
    {
        var disposing = plugin.DisposeAsync().AsTask();
        await scripted.NextAsync("destroy");
        await disposing.WaitAsync(ScriptedPlugin.HangGuard);
    }
}
