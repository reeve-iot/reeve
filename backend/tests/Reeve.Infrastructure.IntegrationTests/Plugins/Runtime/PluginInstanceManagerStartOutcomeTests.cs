using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Telemetry;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Runtime;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstanceManagerStartOutcomeTests : PluginInstanceManagerExitTestBase
{
    [Fact]
    public async Task An_instance_already_running_answers_ok_at_the_version_it_runs()
    {
        var manager = NewManager(new StubFactory());
        await manager.StartInstanceAsync(_instanceId, default);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
    }

    [Fact]
    public async Task A_start_whose_row_is_gone_is_not_started_and_records_nothing()
    {
        var starts = 0;
        var manager = NewManager(new StubFactory { Plugin = new StubPlugin { OnStart = _ => Interlocked.Increment(ref starts) } });
        var gone = Guid.NewGuid();
        _records.SetFinal(gone, TypeId, Registered, InstanceStatus.Running);

        var result = await manager.StartInstanceWithResultAsync(gone, default);

        result.Should().Be(new CallResult.NotStarted(NotStartedReason.RowGone));
        starts.Should().Be(0, "no plugin code runs for a row that is not there");
        _records.Get(gone).Should().BeNull("nothing may outlive an instance whose row is gone");
        Occurrences().Should().BeEmpty("a row that is gone is not a plugin fault");
        await manager.Invoking(m => m.StartInstanceAsync(gone, default)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_start_whose_row_is_disabled_is_not_started_and_records_nothing()
    {
        var starts = 0;
        var manager = NewManager(new StubFactory { Plugin = new StubPlugin { OnStart = _ => Interlocked.Increment(ref starts) } });
        _db.PluginInstances.Single(instance => instance.Id == _instanceId).SetEnabled(false, DateTimeOffset.UtcNow);
        _db.SaveChanges();

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.NotStarted(NotStartedReason.RowDisabled));
        starts.Should().Be(0, "no plugin code runs for a row that says disabled");
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        _records.Get(_instanceId).Should().BeNull("a start that did not run records nothing");
        Occurrences().Should().BeEmpty("a row that says disabled is not a plugin fault");
        await manager.Invoking(m => m.StartInstanceAsync(_instanceId, default)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_reserved_type_id_faults_with_an_occurrence_at_no_version()
    {
        var reserved = Guid.NewGuid();
        AddInstance(reserved, "types");
        var manager = NewManager();

        var result = await manager.StartInstanceWithResultAsync(reserved, default);

        result.Should().Be(new CallResult.Failed("reserved_plugin_type_id", null));
        _records.Get(reserved).Should().Be(new InstanceRecord(reserved, "types", null, InstanceStatus.Faulted));
        Occurrences("types").Should().ContainSingle().Which.Key.Version.Should().BeNull();
        await manager.Invoking(m => m.StartInstanceAsync(reserved, default)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_start_blocked_by_compatibility_faults_without_throwing()
    {
        _enforcer = new FixedEnforcer(CompatibilityDecision.Blocked, "backend too old");
        var manager = NewManager(new StubFactory());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Failed("incompatible_host_version: backend too old", null),
            "no release manifest was judged, so no version was");
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Faulted);
        Occurrences().Should().ContainSingle().Which.LatestReason.Should().Be("incompatible_host_version: backend too old");
        await manager.Invoking(m => m.StartInstanceAsync(_instanceId, default)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_start_of_the_registry_factory_is_judged_and_recorded_at_its_registered_version()
    {
        _enforcer = new FixedEnforcer(CompatibilityDecision.Blocked, "backend too old");
        var manager = NewManager(new StubFactory());

        await manager.StartInstanceWithResultAsync(_instanceId, default);

        _records.Get(_instanceId).Should().Be(new InstanceRecord(_instanceId, TypeId, Registered, InstanceStatus.Faulted));
    }

    [Fact]
    public async Task A_pinned_assembly_whose_type_is_refused_faults_at_its_pin_and_the_registry_factory_does_not_run()
    {
        Assert.SkipUnless(FixturesBuilt(), "fixture DLLs not built in this configuration");
        Install("2.7.4", WithoutFactory);
        Pin("2.7.4");
        var registryPlugin = new StubPlugin();
        var types = new Reeve.Tests.Shared.ScriptedPooledTypes((_, _) => new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection.Refused(
            "no_factory_declared", "The plugin declares no plugin type that runs instances.", RepeatsOnBoot: true));
        var manager = NewManager(new StubFactory { Plugin = registryPlugin }, pooledTypes: types);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Failed("The plugin declares no plugin type that runs instances.", "2.7.4") { RepeatsOnBoot = true });
        _records.Get(_instanceId).Should().Be(new InstanceRecord(_instanceId, TypeId, "2.7.4", InstanceStatus.Faulted));
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().Be("2.7.4");
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
    }

    [Fact]
    public async Task An_instanceless_type_is_not_applicable_and_leaves_no_record()
    {
        var manager = NewManager(instanceless: new HashSet<string>([TypeId], StringComparer.OrdinalIgnoreCase));
        var changes = new List<string>();
        _records.Changed += changes.Add;

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.NotApplicable());
        _records.Get(_instanceId).Should().BeNull();
        Occurrences().Should().BeEmpty();
        changes.Should().BeEmpty("the check comes before starting is written, so no start is ever shown");
    }

    [Fact]
    public async Task An_instanceless_native_type_with_its_dll_on_disk_is_skipped_before_it_loads()
    {
        Assert.SkipUnless(FixturesBuilt(), "fixture DLLs not built in this configuration");
        Install("2.7.4", WithoutFactory);
        Pin("2.7.4");
        var manager = NewManager(instanceless: new HashSet<string>([TypeId], StringComparer.OrdinalIgnoreCase));
        var changes = new List<string>();
        _records.Changed += changes.Add;

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.NotApplicable());
        changes.Should().BeEmpty("the registered version decides before starting is written");
        Occurrences().Should().BeEmpty("the artifact is never loaded, so nothing is judged");
    }

    [Fact]
    public async Task A_type_that_is_not_loaded_fails_at_no_version()
    {
        var manager = NewManager();

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.Version.Should().BeNull();
        _records.Get(_instanceId).Should().Be(new InstanceRecord(_instanceId, TypeId, null, InstanceStatus.Faulted));
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().BeNull();
        await manager.Invoking(m => m.StartInstanceAsync(_instanceId, default))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*is not loaded*");
    }

    [Fact]
    public async Task A_factory_that_claims_another_type_fails_at_its_version()
    {
        var manager = NewManager(new StubFactory { DeclaredTypeId = "other" });

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.Version.Should().Be(Registered);
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().Be(Registered);
    }

    [Fact]
    public async Task A_permission_declaration_that_throws_is_the_plugins_fault()
    {
        var manager = NewManager(new StubFactory { PermissionsThrow = true });

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Failed("permissions getter threw", Registered));
    }

    [Fact]
    public async Task A_host_services_failure_names_no_version()
    {
        _hostServices.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("host services broke"));
        var manager = NewManager(new StubFactory());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Failed("host services broke", null));
        _records.Get(_instanceId).Should().Be(new InstanceRecord(_instanceId, TypeId, Registered, InstanceStatus.Faulted));
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().BeNull();
    }

    [Fact]
    public async Task A_factory_whose_create_throws_fails_at_the_loaded_version()
    {
        var manager = NewManager(new StubFactory { CreateThrows = true });

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Failed("create threw", Registered));
    }

    [Fact]
    public async Task A_plugin_whose_start_throws_fails_at_the_loaded_version_and_the_plain_start_rethrows_it()
    {
        var plugin = new StubPlugin { StartThrows = new InvalidOperationException("boom") };
        var manager = NewManager(new StubFactory { Plugin = plugin });

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Failed("boom", Registered));
        _records.Get(_instanceId).Should().Be(new InstanceRecord(_instanceId, TypeId, Registered, InstanceStatus.Faulted));
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().Be(Registered);
        await manager.Invoking(m => m.StartInstanceAsync(_instanceId, default))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
    }

    [Fact]
    public async Task A_start_that_fails_still_logs_its_fault_and_shows_faulted_health()
    {
        using var probe = new PluginErrorProbe();
        var plugin = new StubPlugin { StartThrows = new InvalidOperationException("boom") };
        var log = new RecordingLogger<PluginInstanceManager>();
        var manager = NewManager(new StubFactory { Plugin = plugin }, logger: log, metrics: probe.Metrics);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Failed>();
        var health = manager.GetHealth(_instanceId);
        health.Status.Should().Be(PluginHealthStatus.Faulted);
        health.Message.Should().Be("boom");
        log.Entries.Should().Contain(entry => entry.Level >= LogLevel.Error);
        probe.Errors.Should().Be(1, "the probe reads the same counter a cancel must leave alone");
    }

    [Fact]
    public async Task A_start_the_caller_cancels_is_a_cancellation_not_a_fault()
    {
        using var caller = new CancellationTokenSource();
        var plugin = new StubPlugin { OnStart = ct => { caller.Cancel(); ct.ThrowIfCancellationRequested(); } };
        var manager = NewManager(new StubFactory { Plugin = plugin });

        var result = await manager.StartInstanceWithResultAsync(_instanceId, caller.Token);

        result.Should().Be(new CallResult.Cancelled());
        _records.Get(_instanceId).Should().Be(new InstanceRecord(_instanceId, TypeId, Registered, InstanceStatus.Stopped));
        Occurrences().Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_the_caller_cancels_logs_no_fault_and_leaves_no_faulted_health()
    {
        using var caller = new CancellationTokenSource();
        using var probe = new PluginErrorProbe();
        var plugin = new StubPlugin { OnStart = ct => { caller.Cancel(); ct.ThrowIfCancellationRequested(); } };
        var log = new RecordingLogger<PluginInstanceManager>();
        var manager = NewManager(new StubFactory { Plugin = plugin }, logger: log, metrics: probe.Metrics);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, caller.Token);

        result.Should().Be(new CallResult.Cancelled());
        manager.GetHealth(_instanceId).Status.Should().NotBe(PluginHealthStatus.Faulted);
        log.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
        Occurrences().Should().BeEmpty();
        probe.Errors.Should().Be(0, "a cancel is not a plugin error");
    }

    [Fact]
    public async Task A_cancelled_start_leaves_the_fault_the_instance_already_had()
    {
        using var caller = new CancellationTokenSource();
        var starts = 0;
        var plugin = new StubPlugin
        {
            OnStart = ct =>
            {
                if (++starts == 1)
                    throw new InvalidOperationException("connection refused");

                caller.Cancel();
                ct.ThrowIfCancellationRequested();
            },
        };
        var manager = NewManager(new StubFactory { Plugin = plugin });

        var faulted = await manager.StartInstanceWithResultAsync(_instanceId, default);
        faulted.Should().Be(new CallResult.Failed("connection refused", Registered));

        var cancelled = await manager.StartInstanceWithResultAsync(_instanceId, caller.Token);

        cancelled.Should().Be(new CallResult.Cancelled());
        var health = manager.GetHealth(_instanceId);
        health.Status.Should().Be(PluginHealthStatus.Faulted, "the attempt learned nothing about the plugin");
        health.Message.Should().Be("connection refused");
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Be("connection refused");
        _records.Get(_instanceId).Should().Be(new InstanceRecord(_instanceId, TypeId, Registered, InstanceStatus.Faulted));
        Occurrences().Should().ContainSingle().Which.LatestReason.Should().Be("connection refused");
    }

    [Fact]
    public async Task A_plugin_that_cancels_itself_has_failed()
    {
        var plugin = new StubPlugin { StartThrows = new OperationCanceledException("own timeout") };
        var manager = NewManager(new StubFactory { Plugin = plugin });

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Failed("own timeout", Registered));
    }

    [Fact]
    public async Task A_start_from_the_registry_is_ok_at_the_version_it_was_registered_at()
    {
        var manager = NewManager(new StubFactory());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
        _records.Get(_instanceId).Should().Be(new InstanceRecord(_instanceId, TypeId, Registered, InstanceStatus.Running));
        Occurrences().Should().BeEmpty();
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
    }

    [Fact]
    public async Task Before_its_code_is_resolved_the_record_is_starting_at_no_version()
    {
        InstanceRecord? seen = null;
        _enforcer = new FixedEnforcer(CompatibilityDecision.Allowed, onEvaluate: () => seen = _records.Get(_instanceId));
        var manager = NewManager(new StubFactory());

        await manager.StartInstanceWithResultAsync(_instanceId, default);

        seen.Should().Be(new InstanceRecord(_instanceId, TypeId, null, InstanceStatus.Starting));
    }

    [Fact]
    public async Task While_the_plugin_starts_its_record_is_starting_at_the_version_it_loaded()
    {
        InstanceRecord? seen = null;
        var plugin = new StubPlugin { OnStart = _ => seen = _records.Get(_instanceId) };
        var manager = NewManager(new StubFactory { Plugin = plugin });

        await manager.StartInstanceWithResultAsync(_instanceId, default);

        seen.Should().Be(new InstanceRecord(_instanceId, TypeId, Registered, InstanceStatus.Starting));
    }

    [Fact]
    public async Task A_start_from_the_pinned_assembly_runs_the_factory_of_its_type_and_is_ok_at_the_pin()
    {
        Assert.SkipUnless(FixturesBuilt(), "fixture DLLs not built in this configuration");
        Install("2.8.0", WithFactory);
        Install("2.7.4", WithFactory);
        Pin("2.7.4");
        var types = new Reeve.Tests.Shared.ScriptedPooledTypes((_, _) => new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeSelection.Selected(new StubFactory(), "2.7.4"));
        var manager = NewManager(new StubFactory { Plugin = new StubPlugin { StartThrows = new InvalidOperationException("the registry factory ran") } }, pooledTypes: types);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok("2.7.4"), "the factory of the pinned assembly runs, not the registry's");
        _records.Get(_instanceId).Should().Be(new InstanceRecord(_instanceId, TypeId, "2.7.4", InstanceStatus.Running));
        types.Asked.Should().ContainSingle().Which.AssemblyPath.Should().Contain("2.7.4");
    }

    [Fact]
    public async Task After_stopping_a_failed_start_is_refused_as_stopping_and_changes_nothing()
    {
        var plugin = new StubPlugin { StartThrows = new InvalidOperationException("disposed while stopping") };
        var manager = NewManager(new StubFactory { Plugin = plugin });
        _lifetime.Stop();

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Refused(RefusalKind.Stopping));
        _records.Get(_instanceId).Should().BeNull();
        Occurrences().Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_cancelled_because_the_host_is_stopping_logs_no_fault()
    {
        var plugin = new StubPlugin { OnStart = _ => { _lifetime.Stop(); throw new OperationCanceledException("stopping"); } };
        var log = new RecordingLogger<PluginInstanceManager>();
        var manager = NewManager(new StubFactory { Plugin = plugin }, logger: log);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Refused(RefusalKind.Stopping));
        manager.GetHealth(_instanceId).Status.Should().NotBe(PluginHealthStatus.Faulted);
        log.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task A_pin_that_cannot_be_read_is_an_occurrence_at_no_version()
    {
        _failingDbScope = 1;
        var manager = NewManager(new StubFactory());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().BeNull();
    }

    [Fact]
    public async Task A_dispose_that_throws_does_not_replace_the_failure()
    {
        var plugin = new StubPlugin
        {
            StartThrows = new InvalidOperationException("boom"),
            DisposeThrows = new InvalidOperationException("dispose broke"),
        };
        var manager = NewManager(new StubFactory { Plugin = plugin });

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Failed("boom", Registered));
        await manager.Invoking(m => m.StartInstanceAsync(_instanceId, default))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
    }

    [Fact]
    public async Task A_recovery_start_that_fails_still_warns_and_the_sweep_goes_on()
    {
        var plugin = new StubPlugin { StartThrows = new InvalidOperationException("boom") };
        var log = new RecordingLogger<PluginInstanceManager>();
        var manager = NewManager(new StubFactory { Plugin = plugin }, logger: log);
        _records.MarkBootFinished();

        var requested = await manager.RecoverEnabledInstancesAsync(default);
        await manager.SettledAsync(_instanceId);
        await log.WhenWarned(message => message.Contains("failed again") && message.Contains(_instanceId.ToString())).WaitAsync(Guard);

        requested.Should().BeGreaterThanOrEqualTo(1, "the instance's start was requested");
        log.Warnings.Should().ContainSingle(message =>
            message.Contains("failed again") && message.Contains(_instanceId.ToString()));
    }

    [Fact]
    public async Task A_started_plugin_whose_publish_a_stop_refused_is_stopped_with_a_live_token_before_it_is_disposed()
    {
        var plugin = new GatedPlugin();
        var manager = NewManager(new GatedFactory(plugin));
        var start = manager.StartInstanceWithResultAsync(_instanceId, default);
        await plugin.StartEntered.Task.WaitAsync(Guard);
        var stop = manager.StopInstanceWithResultAsync(_instanceId, default);

        plugin.ReleaseStart.SetResult();
        var started = await start.WaitAsync(Guard);
        await stop.WaitAsync(Guard);

        started.Should().NotBeOfType<CallResult.Ok>("the stop that superseded it won");
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        plugin.Events.Should().Equal("stop", "dispose");
        plugin.StopTokenWasCancelled.Should().BeFalse("the stop of a started plugin must be able to run");
    }

    [Fact]
    public async Task A_plain_start_keeps_the_standing_fault_visible_until_it_ends_without_one()
    {
        var plugin = new GatedPlugin { FirstStartThrows = new InvalidOperationException("connection refused") };
        var manager = NewManager(new GatedFactory(plugin));
        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().Be(new CallResult.Failed("connection refused", Registered));
        var snapshot = (IPluginFaultSnapshot)manager;
        snapshot.Faulted().Should().ContainSingle(fault => fault.InstanceId == _instanceId);

        var retry = manager.StartInstanceWithResultAsync(_instanceId, default);
        await plugin.StartEntered.Task.WaitAsync(Guard);

        snapshot.Faulted().Should().ContainSingle(fault => fault.InstanceId == _instanceId && fault.Message == "connection refused",
            "the retry is still running, so the instance has not recovered");
        plugin.ReleaseStart.SetResult();
        (await retry.WaitAsync(Guard)).Should().Be(new CallResult.Ok(Registered));
        snapshot.Faulted().Should().NotContain(fault => fault.InstanceId == _instanceId);
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().BeNull();
    }

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private sealed class GatedFactory(GatedPlugin plugin) : IPluginFactory
    {
        public string PluginTypeId => TypeId;
        public string DisplayName => "Gated";
        public string Description => "Hands out one plugin whose start the test gates.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public IReadOnlyList<string> RequestedPermissions => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) => plugin;
    }

    private sealed class GatedPlugin : IReevePlugin
    {
        private int starts;

        public Exception? FirstStartThrows { get; init; }
        public TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Events { get; } = [];
        public bool StopTokenWasCancelled { get; private set; }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref starts) == 1 && FirstStartThrows is not null)
                throw FirstStartThrows;

            StartEntered.TrySetResult();
            await ReleaseStart.Task.ConfigureAwait(false);
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            lock (Events)
            {
                Events.Add("stop");
                StopTokenWasCancelled = cancellationToken.IsCancellationRequested;
            }
            return Task.CompletedTask;
        }

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync()
        {
            lock (Events)
                Events.Add("dispose");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly object gate = new();
        private readonly List<(LogLevel Level, string Message)> entries = [];
        private readonly List<(Func<string, bool> Match, TaskCompletionSource Done)> waiters = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get { lock (gate) return entries.ToArray(); }
        }

        public IEnumerable<string> Warnings => Entries.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message);

        public Task WhenWarned(Func<string, bool> match)
        {
            lock (gate)
            {
                if (entries.Any(entry => entry.Level == LogLevel.Warning && match(entry.Message)))
                    return Task.CompletedTask;
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Add((match, done));
                return done.Task;
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (gate)
            {
                entries.Add((logLevel, message));
                if (logLevel != LogLevel.Warning)
                    return;
                foreach (var waiter in waiters.Where(waiter => waiter.Match(message)).ToList())
                {
                    waiter.Done.TrySetResult();
                    waiters.Remove(waiter);
                }
            }
        }
    }

    private sealed class PluginErrorProbe : IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly DomainMetrics metrics;
        private long errors;

        public PluginErrorProbe()
        {
            var factory = new ProbedMeterFactory();
            metrics = new DomainMetrics(factory);
            listener.InstrumentPublished = (instrument, self) =>
            {
                if (factory.Meters.Contains(instrument.Meter) && instrument.Name == "reeve_plugin_errors_total")
                    self.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref errors, value));
            listener.Start();
        }

        public DomainMetrics Metrics => metrics;

        public long Errors => Interlocked.Read(ref errors);

        public void Dispose()
        {
            listener.Dispose();
            metrics.Dispose();
        }

        private sealed class ProbedMeterFactory : IMeterFactory
        {
            private readonly List<Meter> meters = [];

            public IReadOnlyList<Meter> Meters => meters;

            public Meter Create(MeterOptions options)
            {
                var meter = new Meter(options.Name, options.Version);
                meters.Add(meter);
                return meter;
            }

            public void Dispose()
            {
                foreach (var meter in meters)
                    meter.Dispose();
            }
        }
    }
}
