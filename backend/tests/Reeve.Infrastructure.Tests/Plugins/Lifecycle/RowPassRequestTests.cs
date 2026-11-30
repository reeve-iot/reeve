using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class RowPassRequestTests : PluginInstanceManagerExitTestBase
{
    private readonly ScriptedRowStore _rows = new();
    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) => _rows;

    private (PluginInstanceManager Manager, PluginInstanceRowReconciler Reconciler) Create()
    {
        var manager = NewManager(new StubFactory());
        return (manager, new PluginInstanceRowReconciler(manager,
            NullLogger<PluginInstanceRowReconciler>.Instance));
    }

    [Fact]
    public async Task A_pass_returns_while_the_restart_it_requested_is_still_starting()
    {
        _rows.Cooperative = false;
        var (manager, reconciler) = Create(); var id = Guid.NewGuid();
        var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        _rows.Rows[id] = new(TypeId, true, 2);

        var pass = await RowPass.RunAsync(manager, reconciler, _rows.LoadAsync).WaitAsync(ScriptedRowStore.Guard);
        pass.Acted.Should().Be(1);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        plugin.ReleaseStop.TrySetResult();
        var startRead = await _rows.NextReadAsync();
        startRead.Token.IsCancellationRequested.Should().BeFalse();
        startRead.Release(new(TypeId, true, 2));
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_second_edit_cancels_the_first_restarts_start()
    {
        _rows.Cooperative = false;
        var (manager, reconciler) = Create(); var id = Guid.NewGuid();
        var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        _rows.Rows[id] = new(TypeId, true, 2);
        await RowPass.RunAsync(manager, reconciler, _rows.LoadAsync).WaitAsync(ScriptedRowStore.Guard);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        plugin.ReleaseStop.TrySetResult();
        var first = await _rows.NextReadAsync();
        _rows.Rows[id] = new(TypeId, true, 3);
        await RowPass.RunAsync(manager, reconciler, _rows.LoadAsync).WaitAsync(ScriptedRowStore.Guard);
        first.Token.IsCancellationRequested.Should().BeTrue();
        first.Release(new(TypeId, true, 2));
        var second = await _rows.NextReadAsync();
        second.Token.IsCancellationRequested.Should().BeFalse();
        second.Release(new(TypeId, true, 3));
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task Third_and_fourth_edits_each_cancel_the_start_before_them()
    {
        _rows.Cooperative = false;
        var (manager, reconciler) = Create(); var id = Guid.NewGuid();
        var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        ScriptedRowStore.HeldRead? prior = null;
        for (var revision = 2; revision <= 5; revision++)
        {
            _rows.Rows[id] = new(TypeId, true, revision);
            await RowPass.RunAsync(manager, reconciler, _rows.LoadAsync).WaitAsync(ScriptedRowStore.Guard);
            if (revision == 2)
            {
                await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
                plugin.ReleaseStop.TrySetResult();
            }
            if (prior is not null)
            {
                prior.Token.IsCancellationRequested.Should().BeTrue();
                prior.Release(new(TypeId, true, revision - 1));
            }
            prior = await _rows.NextReadAsync();
        }
        prior!.Token.IsCancellationRequested.Should().BeFalse();
        prior.Release(new(TypeId, true, 5));
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_disabled_row_takes_the_instance_out_at_once_without_waiting_for_its_stop()
    {
        var (manager, reconciler) = Create(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        ((IRunningPluginInstances)manager).NextReadSequence();
        _rows.Rows[id] = new(TypeId, false, 1);
        var pass = await RowPass.RunAsync(manager, reconciler, _rows.LoadAsync).WaitAsync(ScriptedRowStore.Guard);
        pass.Acted.Should().Be(1);
        manager.IsInstanceRunning(id).Should().BeFalse();
        plugin.ReleaseStop.TrySetResult();
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_gone_row_stops_then_forgets_the_record()
    {
        var (manager, reconciler) = Create(); var id = Guid.NewGuid();
        var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        ((IRunningPluginInstances)manager).NextReadSequence();
        _records.SetFinal(id, TypeId, null, InstanceStatus.Stopped);
        var pass = await RowPass.RunAsync(manager, reconciler, _rows.LoadAsync).WaitAsync(ScriptedRowStore.Guard);
        pass.Acted.Should().Be(1);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        plugin.ReleaseStop.TrySetResult();
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
        _records.Get(id).Should().BeNull();
    }

    [Fact]
    public async Task A_failed_restart_is_warned_by_its_observer()
    {
        _rows.Cooperative = false;
        var manager = NewManager(new StubFactory());
        var passLogger = new RecordingLogger();
        var reconciler = new PluginInstanceRowReconciler(manager, passLogger);
        var id = Guid.NewGuid();
        var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        _rows.Rows[id] = new(TypeId, true, 2);

        (await RowPass.RunAsync(manager, reconciler, _rows.LoadAsync).WaitAsync(ScriptedRowStore.Guard)).Acted.Should().Be(1);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        plugin.ReleaseStop.TrySetResult();
        var failedStart = await _rows.NextReadAsync();
        failedStart.Fail(new InvalidOperationException("start failed"));
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
        await passLogger.Warning.WaitAsync(ScriptedRowStore.Guard);
        passLogger.Messages.Should().ContainSingle(message => message.Contains("failed once it was stopped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_disable_during_a_start_that_read_before_the_pass_supersedes_it()
    {
        var (manager, reconciler) = Create(); var id = Guid.NewGuid();
        var starting = manager.StartInstanceWithResultAsync(id, default);
        var read = await _rows.NextReadAsync();
        _rows.Rows[id] = new(TypeId, false, 1);
        var pass = await RowPass.RunAsync(manager, reconciler, _rows.LoadAsync).WaitAsync(ScriptedRowStore.Guard);
        read.Token.IsCancellationRequested.Should().BeTrue();
        pass.Acted.Should().Be(1);
        read.Release(new(TypeId, true, 1));
        await starting.WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_disable_while_a_restart_is_still_stopping_leaves_its_start_to_obey_the_row()
    {
        var (manager, reconciler) = Create(); var id = Guid.NewGuid(); var plugin = new BlockingPlugin();
        LaneHarness.RegisterRunning(manager, id, plugin, 1);
        var restart = manager.RestartInstanceAsync(id, default);
        await plugin.StopEntered.Task.WaitAsync(ScriptedRowStore.Guard);
        _rows.Rows[id] = new(TypeId, false, 1);
        var pass = await RowPass.RunAsync(manager, reconciler, _rows.LoadAsync).WaitAsync(ScriptedRowStore.Guard);
        pass.Acted.Should().Be(0);
        plugin.ReleaseStop.TrySetResult();
        var read = await _rows.NextReadAsync();
        read.Release(new(TypeId, false, 1));
        await restart.WaitAsync(ScriptedRowStore.Guard);
        manager.IsInstanceRunning(id).Should().BeFalse();
    }

    private sealed class RecordingLogger : ILogger<PluginInstanceRowReconciler>
    {
        private readonly object gate = new();
        private readonly List<string> messages = [];
        private readonly TaskCompletionSource warning = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Warning => warning.Task;
        internal IReadOnlyList<string> Messages { get { lock (gate) return messages.ToArray(); } }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (gate) messages.Add(message);
            if (logLevel == LogLevel.Warning && message.Contains("failed once it was stopped", StringComparison.Ordinal)) warning.TrySetResult();
        }
    }
}
