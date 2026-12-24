using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Native.Tests.Suite;
using Reeve.PluginHost.Protocol;
using Reeve.PluginNative;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.PluginHost.Native.Tests;

public sealed class UnansweredTests
{
    private const string Subscriber = "Suite.Subscriber";

    [Fact]
    public async Task A_plugin_that_does_not_answer_for_its_health_is_not_asked_a_second_time_meanwhile()
    {
        var scripted = new ScriptedPlugin([NativeOperations.HealthGet.Name]);
        var plugin = scripted.Create();
        var first = Task.Run(plugin.GetHealth);
        var asked = await scripted.NextAsync("health.get");
        await PassAsync(scripted, first, PoolDeadlines.Health);

        var second = Task.Run(plugin.GetHealth);
        await PassAsync(scripted, second, PoolDeadlines.Health);
        scripted.Unread.Should().Be(0);

        asked.Answer("""{"status":"Healthy"}""");
        var (asking, again) = await AskUntilAskedAsync(scripted, plugin.GetHealth, "health.get");
        again.Answer("""{"status":"Degraded"}""");
        (await asking).Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Fact]
    public async Task A_plugin_that_does_not_answer_for_its_menu_is_not_asked_a_second_time_meanwhile()
    {
        var scripted = new ScriptedPlugin([NativeOperations.MenuGet.Name]);
        var plugin = scripted.Create();
        var first = Task.Run(() => plugin.Views);
        var asked = await scripted.NextAsync("menu.get");
        await PassAsync(scripted, first, PoolDeadlines.Call);

        await PassAsync(scripted, Task.Run(() => plugin.NavigationEntries), PoolDeadlines.Call);
        scripted.Unread.Should().Be(0);

        asked.Answer("{}");
        var (asking, again) = await AskUntilAskedAsync(scripted, () => plugin.Views, "menu.get");
        again.Answer("""{"views":[{"viewId":"main","label":"Main"}]}""");
        (await asking).Should().ContainSingle();
    }

    [Fact]
    public async Task A_state_waits_until_the_one_before_it_has_been_answered()
    {
        var scripted = new ScriptedPlugin([NativeOperations.FeedEvent.Name]);
        var plugin = scripted.Create();
        using var givingUp = new CancellationTokenSource();
        var first = plugin.TakeStateAsync(State("one"), givingUp.Token);
        var asked = await scripted.NextAsync("feed.event");
        await givingUp.CancelAsync();
        await first.Awaiting(static state => state).Should().ThrowAsync<OperationCanceledException>();

        var second = plugin.TakeStateAsync(State("two"), CancellationToken.None);
        var typed = plugin.TakeTypedStateAsync(new TypedDeviceSnapshot(Guid.Empty, "typed", "Light", true, new Dictionary<string, JsonElement>(), DateTimeOffset.UnixEpoch), CancellationToken.None);
        var other = await scripted.NextAsync("feed.event");
        other.Request.TryGetProperty("typed", out _).Should().BeTrue();
        other.Answer();
        await typed;
        scripted.Unread.Should().Be(0);

        asked.Answer();
        var next = await scripted.NextAsync("feed.event");
        next.Request.GetProperty("state").GetProperty("sourceId").GetString().Should().Be("two");
        next.Answer();
        await second.WaitAsync(ScriptedPlugin.HangGuard);
    }

    [Fact]
    public async Task A_subscription_that_is_answered_too_late_is_ended()
    {
        var scripted = new ScriptedPlugin(
            [NativeOperations.AlertSubscribe.Name, NativeOperations.AlertDeliver.Name, NativeOperations.AlertUnsubscribe.Name],
            new PluginPartsDescriptor([], [new AlertSubscriberDescriptor(Subscriber)]));
        var starting = Task.Run(() => NativeAlertSubscriber.Start(scripted.Type, Subscriber, scripted.Services));
        var asked = await scripted.NextAsync("alert.subscribe");
        await PassAsync(scripted, starting, PoolDeadlines.Call);

        asked.Answer();

        var ended = await scripted.NextAsync("alert.unsubscribe");
        ended.Request.GetProperty("subscriptionId").GetGuid().Should().Be(asked.Request.GetProperty("subscriptionId").GetGuid());
        ended.Answer();
    }

    private static async Task PassAsync(ScriptedPlugin scripted, Task asking, TimeSpan patience)
    {
        using var guard = new CancellationTokenSource(ScriptedPlugin.HangGuard);
        while (!asking.IsCompleted)
        {
            guard.Token.ThrowIfCancellationRequested();
            scripted.Time.Advance(patience);
            await Task.WhenAny(asking, Task.Delay(10, guard.Token));
        }

        await asking.Awaiting(static asking => asking).Should().ThrowAsync<TimeoutException>();
    }

    private static async Task<(Task<T> Asking, ScriptedCall Asked)> AskUntilAskedAsync<T>(ScriptedPlugin scripted, Func<T> ask, string name)
    {
        var asked = scripted.NextAsync(name);
        while (true)
        {
            var asking = Task.Run(ask);
            if (await Task.WhenAny(asked, asking) == asked)
            {
                return (asking, await asked);
            }
        }
    }

    private static DeviceStateSnapshot State(string sourceId) => new(Guid.Empty, sourceId, "{}", DateTimeOffset.UnixEpoch);
}
