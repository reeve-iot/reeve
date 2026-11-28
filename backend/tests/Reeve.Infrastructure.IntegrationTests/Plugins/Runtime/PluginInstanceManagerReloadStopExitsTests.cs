using System.Runtime.Loader;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins.Validation;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Runtime;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstanceManagerReloadStopExitsTests : PluginInstanceManagerExitTestBase
{
    private async Task<PluginInstanceManager> RunningManager(StubPlugin? plugin = null)
    {
        var manager = NewManager(new StubFactory { Plugin = plugin ?? new StubPlugin() });
        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().Be(new CallResult.Ok(Registered));
        return manager;
    }

    [Fact]
    public async Task A_clean_stop_is_stopped_and_records_nothing()
    {
        var manager = await RunningManager();

        var result = await manager.StopInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Stopped());
        _records.Get(_instanceId).Should().Be(new InstanceRecord(_instanceId, TypeId, Registered, InstanceStatus.Stopped));
        Occurrences().Should().BeEmpty();
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
    }

    [Fact]
    public async Task A_stop_cancelled_at_the_gate_is_a_cancellation()
    {
        var manager = await RunningManager();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var result = await manager.StopInstanceWithResultAsync(_instanceId, cancelled.Token);

        result.Should().Be(new CallResult.Cancelled());
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
    }

    [Fact]
    public async Task A_stop_whose_StopAsync_throws_failed_to_stop_at_the_running_version_and_does_not_throw()
    {
        var manager = await RunningManager(new StubPlugin { StopThrows = new InvalidOperationException("stop broke") });

        var result = await manager.StopInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.FailedToStop("stop broke", Registered));
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Stopped);
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().Be(Registered);
        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Ok>();
        await manager.Invoking(m => m.StopInstanceAsync(_instanceId, default)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_stop_the_caller_cancels_is_a_cancellation_not_a_fault()
    {
        using var caller = new CancellationTokenSource();
        var manager = await RunningManager(new StubPlugin
        {
            OnStop = ct => { caller.Cancel(); ct.ThrowIfCancellationRequested(); },
        });

        var result = await manager.StopInstanceWithResultAsync(_instanceId, caller.Token);

        result.Should().Be(new CallResult.Cancelled());
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Stopped);
        Occurrences().Should().BeEmpty();
    }

    [Fact]
    public async Task A_disposal_that_throws_failed_to_stop_at_the_running_version_and_the_plain_stop_rethrows_it()
    {
        var plugin = new StubPlugin();
        var manager = await RunningManager(plugin);
        plugin.DisposeThrows = new InvalidOperationException("dispose broke");

        var result = await manager.StopInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.FailedToStop("dispose broke", Registered));
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().Be(Registered);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();

        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Ok>();
        await manager.Invoking(m => m.StopInstanceAsync(_instanceId, default))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("dispose broke");
    }

    [Fact]
    public async Task Stopping_a_faulted_instance_ends_its_fault()
    {
        var manager = NewManager(new StubFactory { CreateThrows = true });
        await manager.StartInstanceWithResultAsync(_instanceId, default);

        var result = await manager.StopInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Stopped());
        _records.Get(_instanceId).Should().Be(new InstanceRecord(_instanceId, TypeId, Registered, InstanceStatus.Stopped));
    }

    [Fact]
    public async Task After_stopping_a_stop_still_answers_stopped()
    {
        var manager = await RunningManager();
        _lifetime.Stop();

        var result = await manager.StopInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Stopped());
    }

    [Fact]
    public async Task Stopping_everything_goes_on_past_an_instance_that_fails_to_stop()
    {
        var failing = new StubPlugin();
        var manager = await RunningManager(failing);
        var other = Guid.NewGuid();
        AddInstance(other, TypeId);
        await manager.StartInstanceWithResultAsync(other, default);
        failing.DisposeThrows = new InvalidOperationException("dispose broke");

        await manager.Invoking(m => m.StopAllAsync(default)).Should().NotThrowAsync();

        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        manager.IsInstanceRunning(other).Should().BeFalse();
    }

    [Fact]
    public async Task A_forget_waits_for_a_start_in_flight_and_keeps_the_record_of_what_it_started()
    {
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var manager = NewManager(new StubFactory
        {
            Plugin = new StubPlugin { OnStart = _ => { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); } },
        });
        var start = Task.Run(() => manager.StartInstanceWithResultAsync(_instanceId, default));
        entered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

        var forget = manager.ForgetInstanceAsync(_instanceId, default);
        await Task.Delay(50);
        forget.IsCompleted.Should().BeFalse("the forget waits for the start's lane operation");
        release.Set();
        await start;
        await forget;

        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Running, "the instance runs here, so its record is true");
    }

    [Fact]
    public async Task A_forget_after_a_failed_start_in_flight_removes_the_record_the_start_wrote()
    {
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var manager = NewManager(new StubFactory
        {
            Plugin = new StubPlugin
            {
                OnStart = _ =>
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                    throw new InvalidOperationException("boom");
                },
            },
        });
        var start = Task.Run(() => manager.StartInstanceWithResultAsync(_instanceId, default));
        entered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

        var forget = manager.ForgetInstanceAsync(_instanceId, default);
        release.Set();
        (await start).Should().BeOfType<CallResult.Failed>();
        await forget;

        _records.Get(_instanceId).Should().BeNull();
    }

    [Fact]
    public async Task A_cancelled_forget_neither_throws_nor_removes_the_record()
    {
        var manager = await RunningManager();
        await manager.StopInstanceWithResultAsync(_instanceId, default);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await manager.ForgetInstanceAsync(_instanceId, cancelled.Token);

        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Stopped, "the record left behind is still true");
    }

    [Fact]
    public async Task A_deleted_instance_is_forgotten()
    {
        var manager = await RunningManager();
        await manager.StopInstanceWithResultAsync(_instanceId, default);

        await manager.ForgetInstanceAsync(_instanceId, default);

        _records.Get(_instanceId).Should().BeNull();
    }

    [Fact]
    public async Task A_restart_whose_disposal_throws_does_not_start_again()
    {
        var plugin = new StubPlugin();
        var manager = await RunningManager(plugin);
        plugin.DisposeThrows = new InvalidOperationException("dispose broke");

        await manager.Invoking(m => m.RestartInstanceAsync(_instanceId, default))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("dispose broke");

        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
    }

    [SkippableFact]
    public async Task A_reload_whose_start_its_row_refuses_leaves_no_load_context_behind()
    {
        Skip.IfNot(FixturesBuilt(), "fixture DLLs not built in this configuration");
        Install("1.0.0", WithFactory);
        Pin("1.0.0");
        var manager = NewManager();
        await manager.StartInstanceAsync(_instanceId, default);
        var contextName = $"Plugin.{TypeId}.{_instanceId:N}";
        AssemblyLoadContext.All.Should().Contain(c => c.Name == contextName,
            "the running instance's context is the one the reload replaces");

        Disable();

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.NotStarted(NotStartedReason.RowDisabled));
        AssemblyLoadContext.All.Should().NotContain(c => c.Name == contextName,
            "the context allocated for a start that never ran is unloaded, not left behind for the finalizer");
    }

    private void Disable()
    {
        _db.PluginInstances.Single(p => p.Id == _instanceId).SetEnabled(false, DateTimeOffset.UtcNow);
        _db.SaveChanges();
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task A_reload_cancelled_at_the_gate_is_a_cancellation()
    {
        var manager = await RunningManager();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, cancelled.Token);

        result.Should().Be(new CallResult.Cancelled());
    }

    [Fact]
    public async Task A_reload_guard_that_throws_fails_the_reload_at_no_version_and_keeps_the_old_instance()
    {
        _reloadGuard = Substitute.For<IPluginReloadGuard>();
        _reloadGuard.BeginAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<IAsyncDisposable>>(_ => throw new InvalidOperationException("guard broke"));
        var manager = await RunningManager();

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Failed("guard broke", null));
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        Occurrences().Should().BeEmpty();
    }

    [SkippableFact]
    public async Task A_preflight_rejection_on_the_targets_artifact_fails_at_the_target_and_keeps_the_old_instance_running()
    {
        Skip.IfNot(FixturesBuilt(), "fixture DLLs not built in this configuration");
        var manager = await RunningManager();
        Install("4.0.0", WithFactory);
        Pin("4.0.0");
        RejectPreflight(PreflightValidationFailure.Codes.TypeMismatch);

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.Version.Should().Be("4.0.0");
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().Be("4.0.0");
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Running);
        await manager.Invoking(m => m.ReloadPluginInstanceAsync(_instanceId, default))
            .Should().ThrowAsync<PluginPreflightException>();
    }

    [SkippableFact]
    public async Task A_preflight_on_a_missing_file_fails_without_a_version()
    {
        Skip.IfNot(FixturesBuilt(), "fixture DLLs not built in this configuration");
        var manager = await RunningManager();
        Install("4.0.0", WithFactory);
        Pin("4.0.0");
        RejectPreflight(PreflightValidationFailure.Codes.AssemblyMissing);

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.Version.Should().BeNull();
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().BeNull();
    }

    [Fact]
    public async Task A_disposal_failure_inside_a_reload_fails_the_reload_with_an_occurrence_at_the_old_version()
    {
        var plugin = new StubPlugin();
        var manager = await RunningManager(plugin);
        plugin.DisposeThrows = new InvalidOperationException("dispose broke");

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Failed("dispose broke", Registered));
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().Be(Registered);
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Stopped);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse("the target never ran");
    }

    [Fact]
    public async Task A_compatibility_blocked_restart_inside_a_reload_is_failed_never_reloaded()
    {
        var enforcer = new FixedEnforcer(CompatibilityDecision.Allowed, "backend too old");
        _enforcer = enforcer;
        var manager = await RunningManager();
        enforcer.Decision = CompatibilityDecision.Blocked;

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.Reason.Should().Be("backend too old");
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Faulted);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
    }

    [Fact]
    public async Task A_reload_is_ok_at_the_new_version_and_carries_the_state_across()
    {
        var manager = await RunningManager(new DrainablePlugin());

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
        _records.Get(_instanceId).Should().Be(new InstanceRecord(_instanceId, TypeId, Registered, InstanceStatus.Running));
        Occurrences().Should().BeEmpty();
        await _audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.drain.succeeded"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_non_fatal_restore_failure_runs_the_new_version_and_records_an_occurrence_at_it()
    {
        var manager = await RunningManager(new DrainablePlugin { RestoreThrows = new InvalidOperationException("restore broke") });

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().Be(Registered);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
    }

    [Fact]
    public async Task A_restore_the_caller_cancels_is_not_blamed_on_the_new_version()
    {
        using var caller = new CancellationTokenSource();
        var manager = await RunningManager(new DrainablePlugin
        {
            OnRestore = ct => { caller.Cancel(); ct.ThrowIfCancellationRequested(); },
        });

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, caller.Token);

        result.Should().Be(new CallResult.Ok(Registered));
        Occurrences().Should().BeEmpty();
    }

    [Fact]
    public async Task A_success_audit_failure_is_not_blamed_on_the_new_version()
    {
        _audit.WriteAsync(Arg.Is<AuditEntry>(e => e.Action == "plugin.drain.succeeded"), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("audit broke"));
        var manager = await RunningManager(new DrainablePlugin());

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
        Occurrences().Should().BeEmpty();
    }

    [Fact]
    public async Task A_restore_audit_failure_leaves_the_reload_ok_and_the_reload_does_not_throw()
    {
        _audit.WriteAsync(Arg.Is<AuditEntry>(e => e.Action == "plugin.drain.failed"), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("audit broke"));
        var manager = await RunningManager(new DrainablePlugin { RestoreThrows = new InvalidOperationException("restore broke") });

        await manager.Invoking(m => m.ReloadPluginInstanceAsync(_instanceId, default)).Should().NotThrowAsync();

        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
    }

    [Fact]
    public async Task A_drain_capture_that_throws_is_an_occurrence_at_the_old_version_and_the_reload_goes_on()
    {
        var manager = await RunningManager(new DrainablePlugin { Capture = _ => throw new InvalidOperationException("capture broke") });

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
        Occurrences().Should().ContainSingle().Which.Should().Match<FaultOccurrences>(
            o => o.Key.Version == Registered && o.LatestReason.Contains("capture broke"));
    }

    [Fact]
    public async Task A_caller_who_gives_up_during_the_drain_capture_cancels_the_reload_and_the_old_instance_keeps_running()
    {
        using var caller = new CancellationTokenSource();
        var manager = await RunningManager(new DrainablePlugin
        {
            Capture = _ => { caller.Cancel(); return new TaskCompletionSource<byte[]?>().Task; },
        });

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, caller.Token);

        result.Should().Be(new CallResult.Cancelled());
        Occurrences().Should().BeEmpty("a caller who gave up is not the plugin running out of time");
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
    }

    [Fact]
    public async Task A_reload_the_caller_gives_up_on_logs_no_error()
    {
        using var caller = new CancellationTokenSource();
        var log = new RecordingLogger<PluginInstanceManager>();
        var manager = NewManager(
            new StubFactory
            {
                Plugin = new DrainablePlugin
                {
                    Capture = _ => { caller.Cancel(); return new TaskCompletionSource<byte[]?>().Task; },
                },
            },
            logger: log);
        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().Be(new CallResult.Ok(Registered));

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, caller.Token);

        result.Should().Be(new CallResult.Cancelled());
        log.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error, "a cancel is not a reload fault");
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private void RejectPreflight(string code) =>
        _preflight.ValidateAsync(Arg.Any<string>(), Arg.Any<PreflightManifest>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PreflightValidationResult.Failure(new PreflightValidationFailure(code, ["rejected"])));
}
