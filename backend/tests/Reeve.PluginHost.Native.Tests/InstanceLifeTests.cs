using AwesomeAssertions;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginNative;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class InstanceLifeTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly Dictionary<string, Action<NativePlugin>> Unbounded = new()
    {
        ["health.get"] = plugin => plugin.GetHealth(),
        ["menu.get"] = plugin => _ = plugin.Views,
        ["input.describe_removal"] = plugin => plugin.DescribeSourceRemoval("lamp-1"),
        ["connection.lost"] = plugin => plugin.TellConnectionLost("gateway"),
    };

    public static TheoryData<string> Operations => [.. Unbounded.Keys];

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task An_instance_that_ends_gives_up_the_calls_that_are_still_running(string operation)
    {
        var entered = NewSignal();
        await using var managed = new ManagedPlugin(operation)
        {
            OnCall = (_, host, reply) =>
            {
                var asked = NativeHost.Of(host);
                entered.SetResult();
                while (!asked.WaitUntilGivenUp(1000))
                {
                }

                ManagedPlugin.Refuse(reply);
            },
        };
        var plugin = managed.Create();
        var asking = Task.Run(() => Unbounded[operation](plugin));
        await entered.Task.WaitAsync(HangGuard);

        await plugin.DisposeAsync().AsTask().WaitAsync(HangGuard);

        managed.Events.Should().Equal(operation, $"{operation} returned", "destroy");
        await asking.WaitAsync(HangGuard).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    [Theory]
    [InlineData("health.get")]
    [InlineData("menu.get")]
    [InlineData("input.describe_removal")]
    public async Task A_question_that_is_never_answered_ends(string operation)
    {
        var entered = NewSignal();
        await using var managed = new ManagedPlugin(operation) { OnCall = (_, _, _) => entered.SetResult() };
        var plugin = managed.Create();
        var asking = Task.Run(() => Unbounded[operation](plugin));
        await entered.Task.WaitAsync(HangGuard);

        managed.Clock.Advance(TimeSpan.FromMinutes(1));

        (await FluentActions.Awaiting(() => asking.WaitAsync(HangGuard)).Should().ThrowAsync<TimeoutException>()).WithMessage($"*{operation}*");
        await plugin.DisposeAsync().AsTask().WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_start_that_is_never_answered_ends_with_its_call()
    {
        var entered = NewSignal();
        await using var managed = new ManagedPlugin { OnStart = _ => entered.SetResult() };
        var plugin = managed.Create();
        using var caller = new CancellationTokenSource();
        var starting = plugin.StartAsync(caller.Token);
        await entered.Task.WaitAsync(HangGuard);

        await caller.CancelAsync();

        await FluentActions.Awaiting(() => starting.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
        await plugin.DisposeAsync().AsTask().WaitAsync(HangGuard);
        managed.Events.Should().Equal("start", "destroy");
    }

    [Fact]
    public async Task A_stop_that_is_never_answered_ends_with_its_call()
    {
        var entered = NewSignal();
        await using var managed = new ManagedPlugin { OnStop = _ => entered.SetResult() };
        var plugin = managed.Create();
        await plugin.StartAsync(CancellationToken.None);
        using var caller = new CancellationTokenSource();
        var stopping = plugin.StopAsync(caller.Token);
        await entered.Task.WaitAsync(HangGuard);

        await caller.CancelAsync();

        await FluentActions.Awaiting(() => stopping.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
        await plugin.DisposeAsync().AsTask().WaitAsync(HangGuard);
        managed.Events.Should().Equal("start", "stop", "destroy");
    }

    [Fact]
    public async Task A_started_instance_is_stopped_when_its_refresh_context_fails()
    {
        await using var managed = new ManagedPlugin("oauth.refresh_context") { OnCall = (_, _, reply) => ManagedPlugin.Refuse(reply) };
        var plugin = managed.Create();

        await FluentActions.Awaiting(() => plugin.StartAsync(CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
        managed.Events.Should().EndWith("stop");
        await plugin.DisposeAsync().AsTask().WaitAsync(HangGuard);

        managed.Events.Count(happened => happened == "stop").Should().Be(1);
        managed.Events.Should().EndWith("destroy");
    }

    [Fact]
    public async Task An_instance_that_started_after_its_call_was_given_up_is_stopped_before_it_is_freed()
    {
        var entered = NewSignal();
        var release = new ManualResetEventSlim();
        await using var managed = new ManagedPlugin
        {
            OnStart = reply =>
            {
                entered.SetResult();
                release.Wait(HangGuard);
                ManagedPlugin.Accept(reply);
            },
        };
        var plugin = managed.Create();
        using var caller = new CancellationTokenSource();
        var starting = plugin.StartAsync(caller.Token);
        await entered.Task.WaitAsync(HangGuard);
        await caller.CancelAsync();
        await FluentActions.Awaiting(() => starting.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();

        var ending = plugin.DisposeAsync().AsTask();
        release.Set();
        await ending.WaitAsync(HangGuard);

        managed.Events.Should().Equal("start", "stop", "destroy");
    }

    [Fact]
    public async Task A_stop_nobody_answers_does_not_keep_an_instance_whose_start_failed()
    {
        var stopped = NewSignal();
        await using var managed = new ManagedPlugin("oauth.refresh_context")
        {
            OnCall = (_, _, reply) => ManagedPlugin.Refuse(reply),
            OnStop = _ => stopped.SetResult(),
        };
        var plugin = managed.Create();
        var starting = plugin.StartAsync(CancellationToken.None);
        await stopped.Task.WaitAsync(HangGuard);

        managed.Clock.Advance(TimeSpan.FromMinutes(1));

        await FluentActions.Awaiting(() => starting.WaitAsync(HangGuard)).Should().ThrowAsync<InvalidOperationException>();
        await plugin.DisposeAsync().AsTask().WaitAsync(HangGuard);
    }

    [Fact]
    public async Task An_instance_that_refused_to_start_is_freed_without_a_stop()
    {
        await using var managed = new ManagedPlugin { OnStart = ManagedPlugin.Refuse };
        var plugin = managed.Create();

        await FluentActions.Awaiting(() => plugin.StartAsync(CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
        await plugin.DisposeAsync().AsTask().WaitAsync(HangGuard);

        managed.Events.Should().Equal("start", "destroy");
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
