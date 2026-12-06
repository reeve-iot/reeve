using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Tests.Egress;
using Reeve.PluginHost.Types;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.PluginHost.Tests.Types;

public sealed class PoolTriggerArmTests
{
    [Fact]
    public async Task A_dispose_has_run_the_lifetime_callbacks_when_it_returns()
    {
        var recording = new RecordingLoggerFactory();
        var arm = NewArm(out var woken, recording);

        await Guarded.For(arm.DisposeAsync().AsTask(), "the arm to end");

        woken.Value.Should().BeTrue("the plugin's registrations on the lifetime run before the source is disposed");
    }

    [Fact]
    public async Task An_abandon_has_run_the_lifetime_callbacks_when_it_returns()
    {
        var recording = new RecordingLoggerFactory();
        var arm = NewArm(out var woken, recording);

        await Guarded.For(arm.AbandonAsync().AsTask(), "the arm to end");

        woken.Value.Should().BeTrue("the plugin's registrations on the lifetime run before the source is disposed");
    }

    [Fact]
    public async Task A_stop_after_a_dispose_logs_no_warning()
    {
        var recording = new RecordingLoggerFactory();
        var arm = NewArm(out _, recording);

        await Guarded.For(arm.DisposeAsync().AsTask(), "the arm to end");
        await Guarded.For(arm.StopAsync(CancellationToken.None), "the arm to stop");
        _ = arm.CancelLifetime();

        recording.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_stop_finds_the_lifetime_cancelled_when_the_trigger_stops()
    {
        var recording = new RecordingLoggerFactory();
        var lifetime = new CancellationTokenSource();
        var trigger = new LifetimeObservingTrigger(lifetime.Token);
        var arm = new PoolTriggerArm(trigger, lifetime, recording.CreateLogger("arm"));

        await Guarded.For(arm.StopAsync(CancellationToken.None), "the arm to stop");
        await Guarded.For(arm.DisposeAsync().AsTask(), "the arm to end");

        trigger.CancelledAtStop.Should().BeTrue("the lifetime is cancelled before the plugin's StopAsync is called");
    }

    [Fact]
    public async Task A_dispose_finds_the_lifetime_cancelled_when_the_trigger_stops()
    {
        var recording = new RecordingLoggerFactory();
        var lifetime = new CancellationTokenSource();
        var trigger = new LifetimeObservingTrigger(lifetime.Token);
        var arm = new PoolTriggerArm(trigger, lifetime, recording.CreateLogger("arm"));

        await Guarded.For(arm.DisposeAsync().AsTask(), "the arm to end");

        trigger.CancelledAtStop.Should().BeTrue("the lifetime is cancelled before the plugin's StopAsync is called");
    }

    private static PoolTriggerArm NewArm(out WokenFlag woken, RecordingLoggerFactory recording)
    {
        var lifetime = new CancellationTokenSource();
        var flag = new WokenFlag();
        lifetime.Token.Register(static state => ((WokenFlag)state!).Value = true, flag);
        var arm = new PoolTriggerArm(new SynchronousTrigger(), lifetime, recording.CreateLogger("arm"));
        woken = flag;
        return arm;
    }

    private sealed class WokenFlag
    {
        public volatile bool Value;
    }

    private sealed class SynchronousTrigger : ITriggerPlugin
    {
        public Task StartAsync(TriggerContext context, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class LifetimeObservingTrigger(CancellationToken lifetime) : ITriggerPlugin
    {
        public bool? CancelledAtStop { get; private set; }

        public Task StartAsync(TriggerContext context, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            CancelledAtStop = lifetime.IsCancellationRequested;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
