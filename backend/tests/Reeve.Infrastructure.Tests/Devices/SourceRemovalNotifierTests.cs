using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Devices;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class SourceRemovalNotifierTests
{
    private static readonly Guid InstanceA = Guid.NewGuid();
    private static readonly Guid InstanceB = Guid.NewGuid();

    private readonly IPluginInstanceManager plugins = Substitute.For<IPluginInstanceManager>();
    private readonly FakeSourceReader reader = new();
    private readonly FakeTimeProvider time = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly CapturingLogger logger = new();
    private readonly SourceRemovalNotifier notifier;

    public SourceRemovalNotifierTests()
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        notifier = new SourceRemovalNotifier(plugins, reader, lifetime, time, logger);
    }

    [Fact]
    public async Task A_removal_reaches_the_plugin_with_the_removed_and_the_remaining_ids()
    {
        var plugin = new RecordingPlugin();
        plugins.GetPlugin(InstanceA).Returns(plugin);
        reader.Remaining[InstanceA] = ["node-9/1"];
        var actor = Guid.NewGuid();

        notifier.Notify([new(InstanceA, "node-7/1"), new(InstanceA, "node-7/2")], actor);
        await notifier.WhenIdleAsync();

        var notice = plugin.Notices.Should().ContainSingle().Subject;
        notice.RemovedSourceIds.Should().BeEquivalentTo("node-7/1", "node-7/2");
        notice.RemainingSourceIds.Should().BeEquivalentTo("node-9/1");
        notice.ActorUserId.Should().Be(actor);
    }

    [Fact]
    public async Task A_batch_over_two_instances_is_one_notice_per_instance()
    {
        var pluginA = new RecordingPlugin();
        var pluginB = new RecordingPlugin();
        plugins.GetPlugin(InstanceA).Returns(pluginA);
        plugins.GetPlugin(InstanceB).Returns(pluginB);

        notifier.Notify([new(InstanceA, "a-1"), new(InstanceB, "b-1"), new(InstanceA, "a-2")], null);
        await notifier.WhenIdleAsync();

        pluginA.Notices.Should().ContainSingle().Which.RemovedSourceIds.Should().BeEquivalentTo("a-1", "a-2");
        pluginB.Notices.Should().ContainSingle().Which.RemovedSourceIds.Should().BeEquivalentTo("b-1");
    }

    [Fact]
    public async Task A_plugin_without_the_interface_or_not_running_is_skipped_and_its_sources_are_not_read()
    {
        plugins.GetPlugin(InstanceA).Returns(Substitute.For<IReevePlugin>());

        notifier.Notify([new(InstanceA, "a-1"), new(InstanceB, "b-1")], null);
        await notifier.WhenIdleAsync();

        reader.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_throwing_plugin_does_not_break_the_notifier_or_the_next_instance()
    {
        var throwing = new RecordingPlugin { Fail = true };
        var healthy = new RecordingPlugin();
        plugins.GetPlugin(InstanceA).Returns(throwing);
        plugins.GetPlugin(InstanceB).Returns(healthy);

        var act = () => notifier.Notify([new(InstanceA, "a-1"), new(InstanceB, "b-1")], null);
        act.Should().NotThrow();
        await notifier.WhenIdleAsync();

        throwing.Notices.Should().ContainSingle();
        healthy.Notices.Should().ContainSingle();
    }

    [Fact]
    public async Task Notify_returns_while_a_slow_plugin_is_still_working()
    {
        var plugin = new RecordingPlugin { Hold = new TaskCompletionSource() };
        plugins.GetPlugin(InstanceA).Returns(plugin);

        notifier.Notify([new(InstanceA, "a-1")], null);
        await plugin.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        plugin.Hold.Task.IsCompleted.Should().BeFalse("the plugin is mid-call, and Notify has already returned");
        plugin.Hold.SetResult();
        await notifier.WhenIdleAsync();
    }

    [Fact]
    public async Task A_plugin_that_never_returns_is_let_go_at_the_bound()
    {
        var plugin = new RecordingPlugin { Hold = new TaskCompletionSource(), IgnoreToken = true };
        plugins.GetPlugin(InstanceA).Returns(plugin);

        notifier.Notify([new(InstanceA, "a-1")], null);
        await plugin.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        time.Advance(SourceRemovalNotifier.DeliveryBound + TimeSpan.FromSeconds(1));

        await notifier.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
        plugin.Notices.Should().ContainSingle("it is told once and not retried");
    }

    [Fact]
    public async Task A_stopping_host_cuts_a_delivery_short()
    {
        var plugin = new RecordingPlugin { Hold = new TaskCompletionSource(), IgnoreToken = true };
        plugins.GetPlugin(InstanceA).Returns(plugin);

        notifier.Notify([new(InstanceA, "a-1")], null);
        await plugin.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        stopping.Cancel();

        await notifier.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_failing_plugin_is_logged_with_the_removed_sources_and_who_removed_them()
    {
        plugins.GetPlugin(InstanceA).Returns(new RecordingPlugin { Fail = true });
        var actor = Guid.NewGuid();

        notifier.Notify([new(InstanceA, "node-7/1"), new(InstanceA, "node-7/2")], actor);
        await notifier.WhenIdleAsync();

        var line = logger.Messages.Should().ContainSingle(m => m.Contains(InstanceA.ToString())).Subject;
        line.Should().Contain("node-7/1").And.Contain("node-7/2").And.Contain(actor.ToString());
    }

    [Fact]
    public async Task A_plugin_let_go_at_the_bound_is_logged_with_the_removed_sources_and_who_removed_them()
    {
        var plugin = new RecordingPlugin { Hold = new TaskCompletionSource(), IgnoreToken = true };
        plugins.GetPlugin(InstanceA).Returns(plugin);
        var actor = Guid.NewGuid();

        notifier.Notify([new(InstanceA, "node-7/1")], actor);
        await plugin.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        time.Advance(SourceRemovalNotifier.DeliveryBound + TimeSpan.FromSeconds(1));
        await notifier.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));

        var line = logger.Messages.Should().ContainSingle(m => m.Contains(InstanceA.ToString())).Subject;
        line.Should().Contain("node-7/1").And.Contain(actor.ToString());
    }

    [Fact]
    public async Task An_instance_that_is_not_running_here_is_logged_but_one_without_the_interface_is_not()
    {
        plugins.GetPlugin(InstanceA).Returns((IReevePlugin?)null);
        plugins.GetPlugin(InstanceB).Returns(Substitute.For<IReevePlugin>());

        notifier.Notify([new(InstanceA, "a-1"), new(InstanceB, "b-1")], null);
        await notifier.WhenIdleAsync();

        logger.Messages.Should().ContainSingle().Which.Should().Contain(InstanceA.ToString());
    }

    [Fact]
    public async Task Describe_gives_the_trimmed_notice_of_a_plugin_that_has_one()
    {
        plugins.GetPlugin(InstanceA).Returns(new RecordingPlugin { Notice = _ => "  Leaves the fabric.  " });

        (await notifier.DescribeAsync(new(InstanceA, "a-1"), CancellationToken.None)).Should().Be("Leaves the fabric.");
    }

    [Fact]
    public async Task Describe_is_null_when_the_plugin_says_nothing_is_not_running_or_lacks_the_interface()
    {
        plugins.GetPlugin(InstanceA).Returns(new RecordingPlugin { Notice = _ => "   " });
        plugins.GetPlugin(InstanceB).Returns(Substitute.For<IReevePlugin>());
        var absent = Guid.NewGuid();
        plugins.GetPlugin(absent).Returns((IReevePlugin?)null);

        (await notifier.DescribeAsync(new(InstanceA, "a-1"), CancellationToken.None)).Should().BeNull();
        (await notifier.DescribeAsync(new(InstanceB, "b-1"), CancellationToken.None)).Should().BeNull();
        (await notifier.DescribeAsync(new(absent, "c-1"), CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(OperationCanceledException))]
    public async Task Describe_swallows_whatever_the_plugin_throws_and_logs_it(Type exception)
    {
        plugins.GetPlugin(InstanceA).Returns(new RecordingPlugin { Notice = _ => throw (Exception)Activator.CreateInstance(exception)! });

        (await notifier.DescribeAsync(new(InstanceA, "a-1"), CancellationToken.None)).Should().BeNull();

        logger.Messages.Should().ContainSingle().Which.Should().Contain(InstanceA.ToString()).And.Contain("a-1");
    }

    [Fact]
    public async Task Describe_cuts_an_over_long_notice()
    {
        plugins.GetPlugin(InstanceA).Returns(new RecordingPlugin { Notice = _ => new string('x', 5000) });

        (await notifier.DescribeAsync(new(InstanceA, "a-1"), CancellationToken.None)).Should().HaveLength(SourceRemovalNotices.MaxLength).And.MatchRegex("^x+$");
    }

    [Fact]
    public async Task Describe_gives_up_on_a_plugin_that_does_not_answer_within_the_bound_and_says_so()
    {
        using var release = new ManualResetEventSlim();
        var plugin = new RecordingPlugin { Notice = _ => { release.Wait(); return "too late"; } };
        plugins.GetPlugin(InstanceA).Returns(plugin);

        var pending = notifier.DescribeAsync(new(InstanceA, "a-1"), CancellationToken.None);
        pending.IsCompleted.Should().BeFalse("the bound has not passed");
        time.Advance(SourceRemovalNotifier.DescribeBound + TimeSpan.FromMilliseconds(1));

        (await pending).Should().BeNull();
        logger.Messages.Should().ContainSingle().Which.Should().Contain(InstanceA.ToString()).And.Contain("a-1");
        release.Set();
    }

    [Fact]
    public async Task Describe_does_not_hold_the_caller_when_the_plugin_blocks_before_answering()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        plugins.GetPlugin(InstanceA).Returns(new RecordingPlugin { Notice = _ => { entered.Set(); release.Wait(); return null; } });

        var pending = notifier.DescribeAsync(new(InstanceA, "a-1"), CancellationToken.None);

        entered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        pending.IsCompleted.Should().BeFalse("the plugin's blocking call runs off the caller's thread");
        release.Set();
        (await pending).Should().BeNull();
    }

    [Fact]
    public async Task Describe_honours_the_callers_own_cancellation()
    {
        using var release = new ManualResetEventSlim();
        plugins.GetPlugin(InstanceA).Returns(new RecordingPlugin { Notice = _ => { release.Wait(); return null; } });
        using var caller = new CancellationTokenSource();

        var pending = notifier.DescribeAsync(new(InstanceA, "a-1"), caller.Token);
        caller.Cancel();

        await pending.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
        release.Set();
    }

    [Fact]
    public async Task A_pooled_handler_is_described_through_its_async_member_within_the_describe_bound()
    {
        var plugin = new AsyncPlugin { Sync = _ => "the synchronous member", Async = (_, token) => Task.Delay(Timeout.Infinite, token).ContinueWith<string?>(_ => null, TaskScheduler.Default) };
        plugins.GetPlugin(InstanceA).Returns(plugin);

        var pending = notifier.DescribeAsync(new(InstanceA, "a-1"), CancellationToken.None);
        await plugin.Entered.Task.WaitAsync(TimeSpan.FromSeconds(60));
        pending.IsCompleted.Should().BeFalse("the bound has not passed");
        plugin.Cancelled.Should().BeFalse();
        time.Advance(SourceRemovalNotifier.DescribeBound + TimeSpan.FromMilliseconds(1));

        (await pending.WaitAsync(TimeSpan.FromSeconds(60))).Should().BeNull();
        plugin.Cancelled.Should().BeTrue("the pool call is cancelled at the bound");
        plugin.SyncCalls.Should().Be(0);
        logger.Messages.Should().ContainSingle().Which.Should().Contain(InstanceA.ToString()).And.Contain("a-1");
    }

    [Fact]
    public async Task A_pooled_handler_that_answers_in_time_gives_its_notice()
    {
        plugins.GetPlugin(InstanceA).Returns(new AsyncPlugin { Async = (sourceId, _) => Task.FromResult<string?>($"Removes {sourceId}") });

        (await notifier.DescribeAsync(new(InstanceA, "a-1"), CancellationToken.None)).Should().Be("Removes a-1");
    }

    [Fact]
    public async Task A_pooled_notice_is_trimmed_and_cut_as_an_in_process_one()
    {
        plugins.GetPlugin(InstanceA).Returns(new AsyncPlugin { Async = (_, _) => Task.FromResult<string?>("  " + new string('x', 5000)) });
        plugins.GetPlugin(InstanceB).Returns(new AsyncPlugin { Async = (_, _) => Task.FromResult<string?>("   ") });

        (await notifier.DescribeAsync(new(InstanceA, "a-1"), CancellationToken.None)).Should().HaveLength(SourceRemovalNotices.MaxLength).And.MatchRegex("^x+$");
        (await notifier.DescribeAsync(new(InstanceB, "b-1"), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_pooled_handler_that_fails_to_describe_gives_no_notice_and_is_logged_as_an_in_process_one()
    {
        plugins.GetPlugin(InstanceA).Returns(new AsyncPlugin { Async = (_, _) => throw new InvalidOperationException("the pool is gone") });

        (await notifier.DescribeAsync(new(InstanceA, "a-1"), CancellationToken.None)).Should().BeNull();

        logger.Messages.Should().ContainSingle().Which.Should().Contain(InstanceA.ToString()).And.Contain("a-1").And.Contain(nameof(InvalidOperationException)).And.NotContain("the pool is gone");
    }

    [Fact]
    public async Task A_pooled_describe_honours_the_callers_own_cancellation()
    {
        var plugin = new AsyncPlugin { Async = (_, token) => Task.Delay(Timeout.Infinite, token).ContinueWith<string?>(_ => null, TaskScheduler.Default) };
        plugins.GetPlugin(InstanceA).Returns(plugin);
        using var caller = new CancellationTokenSource();

        var pending = notifier.DescribeAsync(new(InstanceA, "a-1"), caller.Token);
        await plugin.Entered.Task.WaitAsync(TimeSpan.FromSeconds(60));
        caller.Cancel();

        await pending.Invoking(task => task.WaitAsync(TimeSpan.FromSeconds(60))).Should().ThrowAsync<OperationCanceledException>();
        logger.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task A_handler_that_is_not_pooled_is_described_as_before()
    {
        plugins.GetPlugin(InstanceA).Returns(new RecordingPlugin { Notice = sourceId => $"  Leaves with {sourceId}  " });

        (await notifier.DescribeAsync(new(InstanceA, "a-1"), CancellationToken.None)).Should().Be("Leaves with a-1");
    }

    private sealed class CapturingLogger : ILogger<SourceRemovalNotifier>
    {
        private readonly List<string> messages = [];

        public IReadOnlyList<string> Messages { get { lock (messages) return messages.ToArray(); } }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (messages) messages.Add(formatter(state, exception));
        }
    }

    private sealed class FakeSourceReader : IInstanceSourceReader
    {
        public Dictionary<Guid, string[]> Remaining { get; } = [];
        public List<Guid> Reads { get; } = [];

        public Task<IReadOnlyCollection<string>> ReadExternalIdsAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
        {
            Reads.Add(pluginInstanceId);
            return Task.FromResult<IReadOnlyCollection<string>>(Remaining.GetValueOrDefault(pluginInstanceId) ?? []);
        }
    }

    private sealed class RecordingPlugin : IReevePlugin, IDeviceSourceRemovalHandler
    {
        public List<DeviceSourcesRemovedNotice> Notices { get; } = [];
        public bool Fail { get; init; }
        public TaskCompletionSource? Hold { get; init; }
        public bool IgnoreToken { get; init; }
        public Func<string, string?> Notice { get; init; } = _ => null;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? DescribeSourceRemoval(string sourceId) => Notice(sourceId);

        public async Task OnSourcesRemovedAsync(DeviceSourcesRemovedNotice notice, CancellationToken cancellationToken)
        {
            lock (Notices) Notices.Add(notice);
            Entered.TrySetResult();
            if (Hold is not null)
            {
                await Hold.Task.WaitAsync(IgnoreToken ? CancellationToken.None : cancellationToken);
            }

            if (Fail) throw new InvalidOperationException("the adapter is unreachable");
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class AsyncPlugin : IReevePlugin, IDeviceSourceRemovalHandler, IAsyncSourceRemovalDescriber
    {
        private int syncCalls;
        private int cancelled;

        public Func<string, string?> Sync { get; init; } = _ => null;
        public Func<string, CancellationToken, Task<string?>> Async { get; init; } = (_, _) => Task.FromResult<string?>(null);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SyncCalls => Volatile.Read(ref syncCalls);
        public bool Cancelled => Volatile.Read(ref cancelled) == 1;

        public string? DescribeSourceRemoval(string sourceId)
        {
            Interlocked.Increment(ref syncCalls);
            return Sync(sourceId);
        }

        public async Task<string?> DescribeAsync(string sourceId, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            cancellationToken.Register(() => Volatile.Write(ref cancelled, 1));
            var text = await Async(sourceId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return text;
        }

        public Task OnSourcesRemovedAsync(DeviceSourcesRemovedNotice notice, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
