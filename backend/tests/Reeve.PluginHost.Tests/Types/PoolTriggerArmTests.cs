using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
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

        await arm.DisposeAsync();

        woken.Value.Should().BeTrue("the plugin's registrations on the lifetime run before the source is disposed");
    }

    [Fact]
    public async Task An_abandon_has_run_the_lifetime_callbacks_when_it_returns()
    {
        var recording = new RecordingLoggerFactory();
        var arm = NewArm(out var woken, recording);

        await arm.AbandonAsync();

        woken.Value.Should().BeTrue("the plugin's registrations on the lifetime run before the source is disposed");
    }

    [Fact]
    public async Task A_stop_that_races_a_dispose_logs_no_warning()
    {
        var recording = new RecordingLoggerFactory();
        var arm = NewArm(out _, recording);

        await arm.DisposeAsync();
        await arm.StopAsync(CancellationToken.None);
        _ = arm.CancelLifetime();

        recording.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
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
}
