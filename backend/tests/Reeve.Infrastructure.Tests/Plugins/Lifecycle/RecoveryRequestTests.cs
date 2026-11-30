using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class RecoveryRequestTests : PluginInstanceManagerExitTestBase
{
    private readonly ScriptedRowStore _rows = new() { Cooperative = false };
    private readonly RecordingLogger _logger = new();
    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) => _rows;

    private PluginInstanceManager Create()
    {
        var manager = NewManager(new StubFactory(), logger: _logger);
        _records.MarkBootFinished();
        return manager;
    }

    [Fact]
    public async Task Recovery_requests_nothing_until_boot_has_finished_and_then_what_is_not_running()
    {
        var manager = NewManager(new StubFactory(), logger: _logger); var a = Guid.NewGuid();
        _rows.EnabledRows = [(a, TypeId)];

        (await manager.RecoverEnabledInstancesAsync(default).WaitAsync(ScriptedRowStore.Guard)).Should().Be(0, "the boot pass starts instances once the replica serves");
        _rows.Reads.Should().Be(0);

        _records.MarkBootFinished();
        (await manager.RecoverEnabledInstancesAsync(default).WaitAsync(ScriptedRowStore.Guard)).Should().Be(1);
        (await _rows.NextReadAsync()).Release(null);
        await manager.SettledAsync(a).WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task Recovery_requests_every_start_and_returns_before_any_finishes()
    {
        var manager = Create(); var a = Guid.NewGuid(); var b = Guid.NewGuid();
        _rows.EnabledRows = [(a, TypeId), (b, TypeId)];
        var requested = await manager.RecoverEnabledInstancesAsync(default).WaitAsync(ScriptedRowStore.Guard);
        requested.Should().Be(2);
        var reads = new[] { await _rows.NextReadAsync(), await _rows.NextReadAsync() };
        reads.Select(read => read.Id).Should().BeEquivalentTo([a, b]);
        reads.Should().NotBeEmpty().And.OnlyContain(read => !read.Result.Task.IsCompleted);
        foreach (var read in reads) read.Release(null);
        await Task.WhenAll(manager.SettledAsync(a), manager.SettledAsync(b)).WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_second_recovery_while_both_start_requests_nothing_new()
    {
        var manager = Create(); _rows.EnabledRows = [(Guid.NewGuid(), TypeId), (Guid.NewGuid(), TypeId)];
        (await manager.RecoverEnabledInstancesAsync(default).WaitAsync(ScriptedRowStore.Guard)).Should().Be(2);
        (await manager.RecoverEnabledInstancesAsync(default).WaitAsync(ScriptedRowStore.Guard)).Should().Be(0);
        var reads = new[] { await _rows.NextReadAsync(), await _rows.NextReadAsync() };
        _rows.Reads.Should().Be(2);
        foreach (var read in reads) read.Release(null);
    }

    [Fact]
    public async Task A_third_recovery_after_one_start_ended_requests_only_that_one()
    {
        var manager = Create(); var a = Guid.NewGuid(); var b = Guid.NewGuid();
        _rows.EnabledRows = [(a, TypeId), (b, TypeId)];
        await manager.RecoverEnabledInstancesAsync(default).WaitAsync(ScriptedRowStore.Guard);
        var reads = new[] { await _rows.NextReadAsync(), await _rows.NextReadAsync() };
        var ended = reads.Single(read => read.Id == a);
        ended.Release(null);
        await manager.SettledAsync(a).WaitAsync(ScriptedRowStore.Guard);
        (await manager.RecoverEnabledInstancesAsync(default).WaitAsync(ScriptedRowStore.Guard)).Should().Be(1);
        var next = await _rows.NextReadAsync();
        next.Id.Should().Be(a);
        reads.Single(read => read.Id == b).Release(null);
        next.Release(null);
    }

    [Fact]
    public async Task A_recovery_start_that_fails_is_warned_once_it_ends()
    {
        var manager = Create(); var id = Guid.NewGuid();
        _rows.EnabledRows = [(id, TypeId)];
        (await manager.RecoverEnabledInstancesAsync(default).WaitAsync(ScriptedRowStore.Guard)).Should().Be(1);
        var read = await _rows.NextReadAsync();
        read.Fail(new InvalidOperationException("row read failed"));
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
        await _logger.Warning.WaitAsync(ScriptedRowStore.Guard);
        var warning = _logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("Recovery start", StringComparison.Ordinal)).Which;
        warning.Exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("row read failed");
    }

    [Fact]
    public async Task A_start_that_keeps_failing_before_reading_its_row_backs_off_until_it_is_started_explicitly()
    {
        var manager = Create(); var id = Guid.NewGuid();
        _rows.EnabledRows = [(id, TypeId)];
        async Task FailRecoveryAsync()
        {
            (await manager.RecoverEnabledInstancesAsync(default).WaitAsync(ScriptedRowStore.Guard)).Should().Be(1);
            (await _rows.NextReadAsync()).Fail(new InvalidOperationException("broker unreachable"));
            await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
        }

        await FailRecoveryAsync();
        await FailRecoveryAsync();
        (await manager.RecoverEnabledInstancesAsync(default).WaitAsync(ScriptedRowStore.Guard)).Should().Be(0, "the second failure waits a sweep interval");

        IRunningPluginInstances instances = manager;
        instances.TryRequestRestartIfBehind(id, storedRevision: 2, instances.NextReadSequence(), out _);
        (await manager.RecoverEnabledInstancesAsync(default).WaitAsync(ScriptedRowStore.Guard))
            .Should().Be(0, "a start that failed before reading its row read no revision a newer row could be ahead of");

        var explicitStart = manager.StartInstanceWithResultAsync(id, default);
        (await _rows.NextReadAsync()).Fail(new InvalidOperationException("broker unreachable"));
        await explicitStart.WaitAsync(ScriptedRowStore.Guard);
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
        (await manager.RecoverEnabledInstancesAsync(default).WaitAsync(ScriptedRowStore.Guard)).Should().Be(1, "an explicit start begins the wait again");
        (await _rows.NextReadAsync()).Release(null);
        await manager.SettledAsync(id).WaitAsync(ScriptedRowStore.Guard);
    }

    [Fact]
    public async Task A_recovery_that_joins_a_start_does_not_warn_it_is_reattempting()
    {
        var manager = Create(); var id = Guid.NewGuid();
        _rows.EnabledRows = [(id, TypeId)];
        var start = manager.StartInstanceWithResultAsync(id, default);
        var read = await _rows.NextReadAsync();
        (await manager.RecoverEnabledInstancesAsync(default).WaitAsync(ScriptedRowStore.Guard)).Should().Be(0);
        _logger.Entries.Should().NotContain(entry => entry.Message.Contains("re-attempting start", StringComparison.Ordinal));
        read.Release(null);
        await start.WaitAsync(ScriptedRowStore.Guard);
    }

    private sealed class RecordingLogger : ILogger<PluginInstanceManager>
    {
        private readonly object gate = new();
        private readonly List<(LogLevel Level, Exception? Exception, string Message)> entries = [];
        private readonly TaskCompletionSource warning = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IReadOnlyList<(LogLevel Level, Exception? Exception, string Message)> Entries { get { lock (gate) return entries.ToArray(); } }
        internal Task Warning => warning.Task;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (gate) entries.Add((logLevel, exception, message));
            if (logLevel == LogLevel.Warning && exception is not null
                && message.Contains("Recovery start", StringComparison.Ordinal)) warning.TrySetResult();
        }
    }
}
