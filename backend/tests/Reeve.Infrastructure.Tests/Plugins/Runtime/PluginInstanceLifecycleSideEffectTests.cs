using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginInstanceLifecycleSideEffectTests : PluginInstanceManagerExitTestBase
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);
    private const string PinUnreadable = "the installed version could not be read; the newest version on disk was used";
    private readonly string _database = "lifecycle_side_effects_" + Guid.NewGuid().ToString("N");
    private readonly IPluginInstanceRowStore _rows = Substitute.For<IPluginInstanceRowStore>();
    private readonly RecordingLogger _logger = new();
    private readonly FixedPaths _paths = new();

    public PluginInstanceLifecycleSideEffectTests()
    {
        _rows.LoadForStartAsync(_instanceId, Arg.Any<Reeve.Cluster.IGeneration?>(), Arg.Any<CancellationToken>())
            .Returns(new PluginInstanceRow(TypeId, true, 1));
        AssemblyPathsOverride = _paths;
    }

    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) => _rows;

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_database));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance));
        services.AddScoped(_ => _audit);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    [Fact]
    public async Task A_start_in_place_is_logged_through_the_manager_logger()
    {
        var manager = NewManager(new StubFactory(), logger: _logger);

        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Ok>();

        _logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Information
            && entry.Message == $"Plugin instance {_instanceId} ({TypeId}) started in place.");
    }

    [Fact]
    public async Task A_start_from_the_registry_whose_pin_could_not_be_read_records_it_and_still_starts()
    {
        _paths.Selection = new PluginAssemblyPathSelection.Missing(PinReadFailed: true);
        var manager = NewManager(new StubFactory(), logger: _logger);

        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Ok>();

        Occurrences().Should().ContainSingle(occurrence => occurrence.LatestReason == PinUnreadable)
            .Which.Key.Subject.Should().Be(new FaultSubject.Instance(_instanceId));
    }

    [Fact]
    public async Task A_start_from_an_installed_build_whose_pin_could_not_be_read_records_it_and_still_starts()
    {
        _paths.Selection = new PluginAssemblyPathSelection.Resolved("/plugins/acme.dll", null, PinReadFailed: true);
        var manager = NewManager(pooledTypes: new Reeve.Tests.Shared.ScriptedPooledTypes(
            (_, _) => new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection.Selected(new StubFactory(), "2.0.0")),
            logger: _logger);

        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Ok>()
            .Which.Version.Should().Be("2.0.0");

        Occurrences().Should().ContainSingle(occurrence => occurrence.LatestReason == PinUnreadable);
    }

    [Fact]
    public async Task A_start_its_caller_cancels_after_an_earlier_fault_keeps_that_fault_standing()
    {
        using var caller = new CancellationTokenSource();
        var factory = new SequenceFactory(
            new StubPlugin { StartThrows = new InvalidOperationException("boom") },
            new StubPlugin { OnStart = token => { caller.Cancel(); token.ThrowIfCancellationRequested(); } });
        var manager = NewManager(factory, logger: _logger);
        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Failed>();

        var result = await manager.StartInstanceWithResultAsync(_instanceId, caller.Token);

        result.Should().Be(new CallResult.Cancelled());
        manager.GetHealth(_instanceId).Should().Match<PluginHealthReport>(report =>
            report.Status == PluginHealthStatus.Faulted && report.Message == "boom");
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Faulted);
        _logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Information
            && entry.Message == $"Start of plugin instance {_instanceId} ({TypeId}) was cancelled.");
    }

    [Fact]
    public async Task A_reload_logs_its_start_the_stop_the_new_start_and_its_success_in_that_order()
    {
        var manager = NewManager(new SequenceFactory(new StubPlugin(), new StubPlugin()), logger: _logger);
        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Ok>();
        _logger.Clear();

        (await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Ok>();

        _logger.Entries.Where(entry => entry.Level == LogLevel.Information).Select(entry => entry.Message).Should().Equal(
            $"Starting reload of plugin instance {_instanceId}.",
            $"Plugin instance {_instanceId} stopped.",
            $"Plugin instance {_instanceId} ({TypeId}) started in place.",
            $"Plugin instance {_instanceId} reloaded successfully.");
    }

    [Fact]
    public async Task A_restart_whose_reload_guard_breaks_stops_the_running_copy_and_faults_the_instance()
    {
        var stopped = false;
        var guard = Substitute.For<IPluginReloadGuard>();
        guard.BeginAsync(_instanceId, Arg.Any<CancellationToken>())
            .Returns<ValueTask<IAsyncDisposable>>(_ => throw new InvalidOperationException("guard broke"));
        _reloadGuard = guard;
        var manager = NewManager(new StubFactory { Plugin = new StubPlugin { OnStop = _ => stopped = true } }, logger: _logger);
        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Ok>();

        var result = await manager.RestartInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.Reason.Should().Be("guard broke");
        stopped.Should().BeTrue();
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        manager.GetHealth(_instanceId).Message.Should().Be("guard broke");
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Faulted);
        _logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Error
            && entry.Message == $"The Restart of plugin instance {_instanceId} failed unexpectedly"
            && entry.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task A_recovery_start_that_succeeds_is_logged_as_recovered()
    {
        _rows.LoadEnabledAsync(Arg.Any<CancellationToken>()).Returns([(_instanceId, TypeId)]);
        var recovered = _logger.WaitFor($"Recovered previously-stranded plugin instance {_instanceId}.");
        var manager = NewManager(new StubFactory(), logger: _logger);
        _records.MarkBootFinished();

        (await manager.RecoverEnabledInstancesAsync(default)).Should().Be(1);

        (await recovered.WaitAsync(Guard)).Level.Should().Be(LogLevel.Information);
        _logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning
            && entry.Message == $"Enabled plugin instance {_instanceId} is not running on this replica (reason: never registered); re-attempting start.");
    }

    [Fact]
    public async Task A_recovery_start_whose_row_is_gone_is_logged_as_ending_without_a_start()
    {
        _rows.LoadForStartAsync(_instanceId, Arg.Any<Reeve.Cluster.IGeneration?>(), Arg.Any<CancellationToken>())
            .Returns((PluginInstanceRow?)null);
        _rows.LoadEnabledAsync(Arg.Any<CancellationToken>()).Returns([(_instanceId, TypeId)]);
        var ended = _logger.WaitFor($"Recovery start for plugin instance {_instanceId} ended without starting.");
        var manager = NewManager(new StubFactory(), logger: _logger);
        _records.MarkBootFinished();

        (await manager.RecoverEnabledInstancesAsync(default)).Should().Be(1);

        (await ended.WaitAsync(Guard)).Level.Should().Be(LogLevel.Debug);
        _logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Information
            && entry.Message == $"Plugin instance {_instanceId} (unknown) was not started: its row is gone.");
    }

    private sealed class FixedPaths : IPluginAssemblyPaths
    {
        public PluginAssemblyPathSelection Selection { get; set; } = new PluginAssemblyPathSelection.Missing(PinReadFailed: false);

        public PluginAssemblyPathSelection Resolve(string pluginTypeId) => Selection;

        public (string? Pin, bool ReadFailed) ReadPinnedInstalledVersion(string pluginTypeId) => (null, false);
    }

    private sealed class SequenceFactory(params IReevePlugin[] plugins) : IPluginFactory
    {
        private int _created;

        public string PluginTypeId => TypeId;
        public string DisplayName => "Sequence";
        public string Description => "Hands out one plugin per start.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public IReadOnlyList<string> RequestedPermissions => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            plugins[Interlocked.Increment(ref _created) - 1];
    }

    private sealed class RecordingLogger : ILogger<PluginInstanceManager>
    {
        private readonly Lock _gate = new();
        private readonly List<(LogLevel Level, Exception? Exception, string Message)> _entries = [];
        private readonly List<(string Message, TaskCompletionSource<(LogLevel Level, Exception? Exception, string Message)> Seen)> _waits = [];

        internal IReadOnlyList<(LogLevel Level, Exception? Exception, string Message)> Entries
        {
            get { lock (_gate) return _entries.ToArray(); }
        }

        internal void Clear()
        {
            lock (_gate) _entries.Clear();
        }

        internal Task<(LogLevel Level, Exception? Exception, string Message)> WaitFor(string message)
        {
            var seen = new TaskCompletionSource<(LogLevel Level, Exception? Exception, string Message)>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) _waits.Add((message, seen));
            return seen.Task;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var entry = (logLevel, exception, formatter(state, exception));
            List<TaskCompletionSource<(LogLevel Level, Exception? Exception, string Message)>> matched;
            lock (_gate)
            {
                _entries.Add(entry);
                matched = _waits.Where(wait => wait.Message == entry.Item3).Select(wait => wait.Seen).ToList();
            }

            foreach (var seen in matched)
                seen.TrySetResult(entry);
        }
    }
}
