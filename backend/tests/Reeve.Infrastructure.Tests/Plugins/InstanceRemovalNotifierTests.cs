using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstanceRemovalNotifierTests
{
    private static readonly Guid InstanceId = Guid.NewGuid();
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private readonly IPluginInstanceManager plugins = Substitute.For<IPluginInstanceManager>();
    private readonly FakeTimeProvider time = new();
    private readonly InstanceRemovalNotifier notifier;

    public InstanceRemovalNotifierTests()
    {
        notifier = new InstanceRemovalNotifier(plugins, time, NullLogger<InstanceRemovalNotifier>.Instance);
    }

    [Fact]
    public async Task A_running_plugin_is_told_and_its_release_awaited()
    {
        var gate = new TaskCompletionSource();
        var plugin = Running(new RemovablePlugin { Release = _ => gate.Task });

        var pending = notifier.NotifyAsync(InstanceId);
        pending.IsCompleted.Should().BeFalse("the plugin is still releasing");
        gate.SetResult();

        (await pending.WaitAsync(Guard)).Should().Be(InstanceRemovalOutcome.Released);
        plugin.Calls.Should().Be(1);
    }

    [Fact]
    public async Task An_instance_that_does_not_run_is_reported_as_not_told()
    {
        plugins.GetPlugin(InstanceId).Returns((IReevePlugin?)null);

        notifier.Reaches(InstanceId).Should().BeFalse();
        (await notifier.NotifyAsync(InstanceId)).Should().Be(InstanceRemovalOutcome.NotRunning);
        (await notifier.DescribeAsync(InstanceId, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_plugin_without_the_contract_has_nothing_to_release()
    {
        plugins.GetPlugin(InstanceId).Returns(Substitute.For<IReevePlugin>());

        notifier.Reaches(InstanceId).Should().BeTrue();
        (await notifier.NotifyAsync(InstanceId)).Should().Be(InstanceRemovalOutcome.NothingToRelease);
        (await notifier.DescribeAsync(InstanceId, CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(OperationCanceledException))]
    public async Task A_plugin_that_fails_to_release_is_reported_as_failed(Type exception)
    {
        Running(new RemovablePlugin { Release = _ => Task.FromException((Exception)Activator.CreateInstance(exception)!) });

        (await notifier.NotifyAsync(InstanceId)).Should().Be(InstanceRemovalOutcome.Failed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_plugin_that_does_not_finish_in_time_is_cancelled_and_let_go(bool honoursTheToken)
    {
        var token = CancellationToken.None;
        Running(new RemovablePlugin
        {
            Release = given =>
            {
                token = given;
                return Task.Delay(Timeout.Infinite, honoursTheToken ? given : CancellationToken.None);
            },
        });

        var pending = notifier.NotifyAsync(InstanceId);
        time.Advance(InstanceRemovalNotifier.DeliveryBound - TimeSpan.FromMilliseconds(1));
        pending.IsCompleted.Should().BeFalse("the bound has not passed");
        time.Advance(TimeSpan.FromMilliseconds(1));

        (await pending.WaitAsync(Guard)).Should().Be(InstanceRemovalOutcome.TimedOut);
        token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task The_notice_of_a_plugin_is_trimmed()
    {
        Running(new RemovablePlugin { Describe = _ => Task.FromResult<string?>("  Also unpairs the bridge.  ") });

        (await notifier.DescribeAsync(InstanceId, CancellationToken.None)).Should().Be("Also unpairs the bridge.");
    }

    [Fact]
    public async Task A_plugin_that_fails_to_describe_gives_no_notice()
    {
        Running(new RemovablePlugin { Describe = _ => throw new InvalidOperationException("the pool is gone") });

        (await notifier.DescribeAsync(InstanceId, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_plugin_that_describes_too_slowly_gives_no_notice()
    {
        Running(new RemovablePlugin { Describe = NeverDescribe });

        var pending = notifier.DescribeAsync(InstanceId, CancellationToken.None);
        time.Advance(InstanceRemovalNotifier.DescribeBound);

        (await pending.WaitAsync(Guard)).Should().BeNull();
    }

    [Fact]
    public async Task Describe_honours_the_callers_own_cancellation()
    {
        Running(new RemovablePlugin { Describe = NeverDescribe });
        using var caller = new CancellationTokenSource();

        var pending = notifier.DescribeAsync(InstanceId, caller.Token);
        await caller.CancelAsync();

        await pending.Invoking(task => task.WaitAsync(Guard)).Should().ThrowAsync<OperationCanceledException>();
    }

    private static async Task<string?> NeverDescribe(CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        return null;
    }

    private RemovablePlugin Running(RemovablePlugin plugin)
    {
        plugins.GetPlugin(InstanceId).Returns(plugin);
        return plugin;
    }

    private sealed class RemovablePlugin : IReevePlugin, IInstanceRemovalHandler, IAsyncInstanceRemovalDescriber
    {
        public Func<CancellationToken, Task> Release { get; init; } = _ => Task.CompletedTask;
        public Func<CancellationToken, Task<string?>> Describe { get; init; } = _ => Task.FromResult<string?>(null);
        public int Calls { get; private set; }

        public Task<string?> DescribeAsync(CancellationToken cancellationToken) => Describe(cancellationToken);

        public Task OnInstanceRemovingAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Release(cancellationToken);
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
