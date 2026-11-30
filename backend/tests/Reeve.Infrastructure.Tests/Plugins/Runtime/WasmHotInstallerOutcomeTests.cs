using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Bootstrap;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class WasmHotInstallerOutcomeTests : IDisposable
{
    private const string Target = "5.0.0";
    private const string PreviousVersion = "4.0.0";
    private const string NativeType = "com.example.native";
    private const string WasmType = "com.example.sink";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-activation-outcome-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _repositoryId = Guid.NewGuid();
    private readonly IPluginArtifactRePull _rePull = Substitute.For<IPluginArtifactRePull>();
    private readonly Microsoft.Extensions.DependencyInjection.IServiceScopeFactory _scopeFactory =
        Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
    private readonly IWasmRegistrar _wasmRegistrar = Substitute.For<IWasmRegistrar>();
    private readonly INativePluginTypeRegistrar _nativeRegistrar = Substitute.For<INativePluginTypeRegistrar>();
    private readonly IPluginInstanceManager _manager = Substitute.For<IPluginInstanceManager>();
    private readonly FakeEnabledPluginInstanceIds _enabled = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
    private readonly IPluginRollTurns _turns = Substitute.For<IPluginRollTurns>();
    private IPluginRollFenceCheck _fenceCheck = Substitute.For<IPluginRollFenceCheck>();
    private bool _safeMode;
    private readonly IPluginInstallationRecords _installations = Substitute.For<IPluginInstallationRecords>();
    private string _installedVersion = Target;

    public WasmHotInstallerOutcomeTests()
    {
        _nativeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(true, NativeType, null) { Result = new CallResult.Ok(Target) });
        _wasmRegistrar.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), Arg.Any<string?>(), Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(new WasmRegisterOutcome(true, WasmPluginKind.NotificationSink, WasmType, null) { Result = new CallResult.Ok(Target) });
        _manager.ReloadPluginInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new CallResult.Ok(Target));
        _manager.StartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new CallResult.Ok(Target));
        _manager.StopInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new CallResult.Stopped());
        _manager.GetRunningInstanceIds(Arg.Any<string>()).Returns(Array.Empty<Guid>());
        _manager.BeginSwapAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IAsyncDisposable>(NoPluginReloadGuard.Nothing));
        _installations.ReadAllAsync(Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<PluginInstallation>)
        [
            new PluginInstallation(_repositoryId, NativeType, _installedVersion, Guid.NewGuid(), DateTimeOffset.UnixEpoch),
            new PluginInstallation(_repositoryId, WasmType, _installedVersion, Guid.NewGuid(), DateTimeOffset.UnixEpoch),
        ]);
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IPluginInstallationRecords)).Returns(_installations);
        var scope = Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScope>();
        scope.ServiceProvider.Returns(services);
        _scopeFactory.CreateScope().Returns(scope);
    }

    public void Dispose()
    {
        _stopping.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_native_activation_that_reloads_and_starts_at_the_target_succeeds_with_every_call()
    {
        StageNative();
        var running = Guid.NewGuid();
        var notRunning = EnabledInstance(NativeType);
        _manager.GetRunningInstanceIds(NativeType).Returns([running]);

        var outcome = await Activate(NativeType);

        outcome.Verdict.Should().Be(ActivationVerdict.Succeeded);
        outcome.Calls.Should().Equal(
            new ActivationCall(CallKind.Registration, new FaultSubject.Registration(NativeType), new CallResult.Ok(Target)),
            new ActivationCall(CallKind.Reload, new FaultSubject.Instance(running), new CallResult.Ok(Target)),
            new ActivationCall(CallKind.Start, new FaultSubject.Instance(notRunning), new CallResult.Ok(Target)));
    }

    [Fact]
    public async Task A_native_enabled_but_broken_instance_fails_the_verdict()
    {
        StageNative();
        var broken = EnabledInstance(NativeType);
        _manager.StartInstanceWithResultAsync(broken, Arg.Any<CancellationToken>()).Returns(new CallResult.Failed("boom", Target));

        var outcome = await Activate(NativeType);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        outcome.Calls.Should().Contain(new ActivationCall(
            CallKind.Start, new FaultSubject.Instance(broken), new CallResult.Failed("boom", Target)));
    }

    [Fact]
    public async Task A_wasm_enabled_but_broken_instance_fails_the_verdict()
    {
        StageWasm();
        var broken = EnabledInstance(WasmType);
        _manager.StartInstanceWithResultAsync(broken, Arg.Any<CancellationToken>()).Returns(new CallResult.Failed("trap", Target));

        var outcome = await Activate(WasmType);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
    }

    [Fact]
    public async Task A_failed_best_effort_sensitive_migration_does_not_block_wasm_activation()
    {
        StageWasm();
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(WasmType);
        factory.ConfigurationSchema.Returns([
            new PluginConfigField("secret", "Secret", PluginConfigFieldType.Text, true, true, null, null),
        ]);
        _registry.TryRegister(factory, PluginFactoryOrigin.HotNativeInstall, Target).Should().BeTrue();
        var enabled = EnabledInstance(WasmType);
        _scopeFactory.When(scope => scope.CreateScope())
            .Do(_ => throw new InvalidOperationException("migration scope unavailable"));

        var outcome = await Activate(WasmType);

        outcome.Verdict.Should().Be(ActivationVerdict.Succeeded);
        outcome.Calls.Should().Contain(new ActivationCall(
            CallKind.Start, new FaultSubject.Instance(enabled), new CallResult.Ok(Target)));
    }

    [Fact]
    public async Task A_wasm_activation_records_its_stops_and_its_starts()
    {
        StageWasm();
        var running = Guid.NewGuid();
        var enabled = EnabledInstance(WasmType);
        _manager.GetRunningInstanceIds(WasmType).Returns([running]);

        var outcome = await Activate(WasmType);

        outcome.Verdict.Should().Be(ActivationVerdict.Succeeded);
        outcome.Calls.Should().Equal(
            new ActivationCall(CallKind.Registration, new FaultSubject.Registration(WasmType), new CallResult.Ok(Target)),
            new ActivationCall(CallKind.Stop, new FaultSubject.Instance(running), new CallResult.Stopped()),
            new ActivationCall(CallKind.Start, new FaultSubject.Instance(enabled), new CallResult.Ok(Target)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_start_answered_by_a_copy_an_earlier_operation_loaded_is_reloaded_once_onto_the_target(bool native)
    {
        var pluginTypeId = native ? NativeType : WasmType;
        if (native) StageNative(); else StageWasm();
        var reloadingForGrant = EnabledInstance(pluginTypeId);
        _manager.StartInstanceWithResultAsync(reloadingForGrant, Arg.Any<CancellationToken>()).Returns(new CallResult.Ok(PreviousVersion));

        var outcome = await Activate(pluginTypeId);

        outcome.Verdict.Should().Be(ActivationVerdict.Succeeded);
        outcome.Calls.Where(call => call.Subject == new FaultSubject.Instance(reloadingForGrant)).Should().Equal(
            new ActivationCall(CallKind.Start, new FaultSubject.Instance(reloadingForGrant), new CallResult.Ok(Target)));
        await _manager.Received(1).ReloadPluginInstanceWithResultAsync(reloadingForGrant, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_start_still_at_another_version_after_its_one_reload_fails_the_verdict(bool native)
    {
        var pluginTypeId = native ? NativeType : WasmType;
        if (native) StageNative(); else StageWasm();
        var stuck = EnabledInstance(pluginTypeId);
        _manager.StartInstanceWithResultAsync(stuck, Arg.Any<CancellationToken>()).Returns(new CallResult.Ok(PreviousVersion));
        _manager.ReloadPluginInstanceWithResultAsync(stuck, Arg.Any<CancellationToken>()).Returns(new CallResult.Ok(PreviousVersion));

        var outcome = await Activate(pluginTypeId);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        outcome.Calls.Where(call => call.Subject == new FaultSubject.Instance(stuck)).Should().Equal(
            new ActivationCall(CallKind.Start, new FaultSubject.Instance(stuck), new CallResult.Ok(PreviousVersion)));
        await _manager.Received(1).ReloadPluginInstanceWithResultAsync(stuck, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_follow_up_reload_that_fails_in_the_wasm_versions_own_start_needs_no_restart()
    {
        StageWasm();
        var trapping = EnabledInstance(WasmType);
        _manager.StartInstanceWithResultAsync(trapping, Arg.Any<CancellationToken>()).Returns(new CallResult.Ok(PreviousVersion));
        _manager.ReloadPluginInstanceWithResultAsync(trapping, Arg.Any<CancellationToken>()).Returns(new CallResult.Failed("trap", Target));

        var outcome = await Activate(WasmType);

        ActivationRemedyFunction.Classify(outcome, ActivationLane.Wasm, bootOnlyPartsPending: false).Remedy
            .Should().Be(ActivationRemedy.None);
    }

    [Fact]
    public async Task A_follow_up_reload_of_an_instance_gone_meanwhile_leaves_the_activation_succeeded()
    {
        StageNative();
        var disabledMeanwhile = EnabledInstance(NativeType);
        _manager.StartInstanceWithResultAsync(disabledMeanwhile, Arg.Any<CancellationToken>()).Returns(new CallResult.Ok(PreviousVersion));
        _manager.ReloadPluginInstanceWithResultAsync(disabledMeanwhile, Arg.Any<CancellationToken>()).Returns(new CallResult.Gone());

        var outcome = await Activate(NativeType);

        outcome.Verdict.Should().Be(ActivationVerdict.Succeeded);
    }

    public static TheoryData<CallResult> StartsThatAreNotReloaded() => new()
    {
        new CallResult.Ok(Target),
        new CallResult.Ok(null),
        new CallResult.Failed("boom", Target),
        new CallResult.NotStarted(NotStartedReason.RowDisabled),
        new CallResult.Cancelled(),
    };

    [Theory]
    [MemberData(nameof(StartsThatAreNotReloaded))]
    public async Task A_start_that_is_not_an_answer_at_another_version_is_not_reloaded(CallResult answer)
    {
        StageNative();
        var started = EnabledInstance(NativeType);
        _manager.StartInstanceWithResultAsync(started, Arg.Any<CancellationToken>()).Returns(answer);

        await Activate(NativeType);

        await _manager.DidNotReceive().ReloadPluginInstanceWithResultAsync(started, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_start_at_another_version_is_not_reloaded_once_the_record_names_a_different_version()
    {
        StageNative();
        var started = EnabledInstance(NativeType);
        _manager.StartInstanceWithResultAsync(started, Arg.Any<CancellationToken>()).Returns(new CallResult.Ok("6.0.0"));
        _installedVersion = "6.0.0";

        await Activate(NativeType);

        await _manager.DidNotReceive().ReloadPluginInstanceWithResultAsync(started, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_start_at_another_version_is_not_reloaded_when_the_record_cannot_be_read()
    {
        StageNative();
        var started = EnabledInstance(NativeType);
        _manager.StartInstanceWithResultAsync(started, Arg.Any<CancellationToken>()).Returns(new CallResult.Ok(PreviousVersion));
        _installations.ReadAllAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("database unreachable"));

        await Activate(NativeType);

        await _manager.DidNotReceive().ReloadPluginInstanceWithResultAsync(started, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_type_activated_without_a_target_version_reloads_no_started_instance()
    {
        StageWasm();
        var started = EnabledInstance(WasmType);
        _manager.StartInstanceWithResultAsync(started, Arg.Any<CancellationToken>()).Returns(new CallResult.Ok(PreviousVersion));
        var manifest = InstalledPluginManifest.TryRead(Path.Combine(_root, _repositoryId.ToString("D"), Target))!;

        await Installer().RegisterAndActivateAsync(manifest, version: null, CancellationToken.None);

        await _manager.Received(1).StartInstanceWithResultAsync(started, Arg.Any<CancellationToken>());
        await _manager.DidNotReceive().ReloadPluginInstanceWithResultAsync(started, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_disable_of_another_instance_mid_activation_does_not_fail_it()
    {
        StageNative();
        EnabledInstance(NativeType);
        var disabledMeanwhile = EnabledInstance(NativeType);
        _manager.StartInstanceWithResultAsync(disabledMeanwhile, Arg.Any<CancellationToken>()).Returns(new CallResult.NotStarted(NotStartedReason.RowDisabled));

        var outcome = await Activate(NativeType);

        outcome.Verdict.Should().Be(ActivationVerdict.Succeeded);
    }

    [Fact]
    public async Task The_sweep_restarting_a_failed_instance_does_not_turn_the_failure_into_success()
    {
        StageNative();
        var broken = EnabledInstance(NativeType);
        _manager.StartInstanceWithResultAsync(broken, Arg.Any<CancellationToken>()).Returns(new CallResult.Failed("boom", Target));
        var records = Records();

        var outcome = await Activate(NativeType, records);
        records.SetFinal(broken, NativeType, Target, InstanceStatus.Running);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
    }

    [Fact]
    public async Task A_native_registration_that_throws_is_a_failed_registration_and_the_instances_are_still_reloaded()
    {
        StageNative();
        var running = Guid.NewGuid();
        _manager.GetRunningInstanceIds(NativeType).Returns([running]);
        _nativeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("disk"));

        var outcome = await Activate(NativeType);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        outcome.Calls[0].Should().Be(new ActivationCall(
            CallKind.Registration, new FaultSubject.Registration(NativeType), new CallResult.Failed("disk", null)));
        await _manager.Received(1).ReloadPluginInstanceWithResultAsync(running, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_enabled_set_that_cannot_be_read_fails_the_activation_rather_than_reading_as_empty(bool native)
    {
        if (native) StageNative(); else StageWasm();
        _enabled.Fault = () => new TimeoutException("database unreachable");

        var outcome = await Activate(native ? NativeType : WasmType);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        outcome.Reason.Should().Contain("enabled instances could not be read");
    }

    [Fact]
    public async Task In_safe_mode_the_activation_registers_and_starts_or_reloads_nothing()
    {
        StageNative();
        var running = Guid.NewGuid();
        var notRunning = EnabledInstance(NativeType);
        _manager.GetRunningInstanceIds(NativeType).Returns([running]);
        _safeMode = true;

        var outcome = await Activate(NativeType);

        outcome.Calls.Should().Equal(
            new ActivationCall(CallKind.Registration, new FaultSubject.Registration(NativeType), new CallResult.Ok(Target)),
            new ActivationCall(CallKind.Reload, new FaultSubject.Instance(running), new CallResult.SkippedSafeMode()),
            new ActivationCall(CallKind.Start, new FaultSubject.Instance(notRunning), new CallResult.SkippedSafeMode()));
        await _manager.DidNotReceiveWithAnyArgs().ReloadPluginInstanceWithResultAsync(default, default);
        await _manager.DidNotReceiveWithAnyArgs().StartInstanceWithResultAsync(default, default);
    }

    [Fact]
    public async Task In_safe_mode_a_wasm_activation_stops_and_starts_nothing()
    {
        StageWasm();
        var enabled = EnabledInstance(WasmType);
        _manager.GetRunningInstanceIds(WasmType).Returns([Guid.NewGuid()]);
        _safeMode = true;

        var outcome = await Activate(WasmType);

        outcome.Calls.Should().Contain(new ActivationCall(
            CallKind.Start, new FaultSubject.Instance(enabled), new CallResult.SkippedSafeMode()));
        await _manager.DidNotReceiveWithAnyArgs().StopInstanceWithResultAsync(default, default);
        await _manager.DidNotReceiveWithAnyArgs().StartInstanceWithResultAsync(default, default);
    }

    [Fact]
    public async Task A_swap_bracket_that_cannot_be_taken_fails_the_activation_and_nothing_is_stopped()
    {
        StageWasm();
        EnabledInstance(WasmType);
        _manager.GetRunningInstanceIds(WasmType).Returns([Guid.NewGuid()]);
        _manager.BeginSwapAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<IAsyncDisposable>>(_ => throw new InvalidOperationException("fence"));

        var outcome = await Activate(WasmType);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        await _manager.DidNotReceiveWithAnyArgs().StopInstanceWithResultAsync(default, default);
    }

    [Fact]
    public async Task A_swap_bracket_that_cannot_be_lifted_fails_the_activation_after_every_call()
    {
        StageWasm();
        var enabled = EnabledInstance(WasmType);
        _manager.BeginSwapAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IAsyncDisposable>(new ThrowingBracket()));

        var outcome = await Activate(WasmType);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        outcome.Reason.Should().Contain("could not be lifted");
        outcome.Calls.Should().Contain(new ActivationCall(CallKind.Start, new FaultSubject.Instance(enabled), new CallResult.Ok(Target)));
    }

    [Fact]
    public async Task A_bad_repository_id_did_not_run_and_is_not_ready()
    {
        var outcome = await Installer().EnsureLocalAndActivateAsync(
            new PluginInstallEvent("not-a-guid", NativeType, Target, "Native", "replica-b"), CancellationToken.None);

        outcome.DidNotRun.Should().Be(DidNotRunReason.NotReady);
        outcome.Verdict.Should().BeNull();
    }

    [Fact]
    public async Task An_artifact_without_a_readable_manifest_did_not_run_and_is_not_ready()
    {
        var dir = Path.Combine(_root, "empty");
        Directory.CreateDirectory(dir);
        _rePull.EnsureArtifactPresentAsync(_repositoryId, Target, Arg.Any<CancellationToken>()).Returns(dir);

        (await Activate(NativeType)).DidNotRun.Should().Be(DidNotRunReason.NotReady);
    }

    [Fact]
    public async Task An_artifact_that_cannot_be_fetched_did_not_run_and_is_not_ready()
    {
        _rePull.EnsureArtifactPresentAsync(_repositoryId, Target, Arg.Any<CancellationToken>())
            .ThrowsAsync(new PluginInstallFailedException("release_not_found", "gone"));

        (await Activate(NativeType)).DidNotRun.Should().Be(DidNotRunReason.NotReady);
    }

    [Fact]
    public async Task An_artifact_the_re_pull_judged_is_a_failed_registration_at_the_target_with_an_occurrence()
    {
        _rePull.EnsureArtifactPresentAsync(_repositoryId, Target, Arg.Any<CancellationToken>())
            .ThrowsAsync(new PluginInstallFailedException("sha256_mismatch", "bad bytes"));
        var records = Records();

        var outcome = await Activate(NativeType, records);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        outcome.Calls.Should().ContainSingle().Which.Result.Should().Be(new CallResult.Failed("sha256_mismatch: bad bytes", Target));
        records.Occurrences.ForType(NativeType).Should().ContainSingle().Which.Key.Version.Should().Be(Target);
    }

    [Theory]
    [InlineData("signature_required", true)]
    [InlineData("signature_key_not_configured", false)]
    [InlineData("signature_artifact_unreadable", false)]
    public async Task A_re_pulled_signature_refusal_blames_the_target_only_when_the_verifier_judged_it(
        string reason, bool judged)
    {
        _rePull.EnsureArtifactPresentAsync(_repositoryId, Target, Arg.Any<CancellationToken>())
            .ThrowsAsync(new PluginInstallFailedException(reason, "refused"));
        var records = Records();

        var outcome = await Activate(NativeType, records);

        if (judged)
        {
            outcome.Verdict.Should().Be(ActivationVerdict.Failed);
            records.Occurrences.ForType(NativeType).Should().ContainSingle().Which.Key.Version.Should().Be(Target);
        }
        else
        {
            outcome.DidNotRun.Should().Be(DidNotRunReason.NotReady);
            records.Occurrences.ForType(NativeType).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task After_stopping_a_failed_call_interrupts_the_activation_instead_of_failing_it()
    {
        StageNative();
        var broken = EnabledInstance(NativeType);
        _manager.StartInstanceWithResultAsync(broken, Arg.Any<CancellationToken>()).Returns(new CallResult.Failed("boom", Target));
        var records = Records();
        _stopping.Cancel();

        var outcome = await Activate(NativeType, records);

        outcome.Verdict.Should().Be(ActivationVerdict.Interrupted);
    }

    [Fact]
    public async Task A_refusal_before_the_registry_replace_registers_nothing()
    {
        StageWasm();
        EnabledInstance(WasmType);
        _manager.GetRunningInstanceIds(WasmType).Returns([Guid.NewGuid()]);
        _turns.RenewAsync(default!, default, default, default).ReturnsForAnyArgs(RenewResult.LeaseLost);
        _fenceCheck = RealFenceCheck();
        using var turn = PluginRollAmbientTurn.Begin(WasmType, Guid.NewGuid(), Guid.NewGuid());

        var outcome = await Activate(WasmType);

        await _wasmRegistrar.DidNotReceiveWithAnyArgs().RegisterOrReplaceAsync(default!, default, default!, default);
        await _manager.DidNotReceiveWithAnyArgs().BeginSwapAsync(default!, default);
        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        outcome.Calls.Should().Equal(new ActivationCall(
            CallKind.Registration, new FaultSubject.Registration(WasmType), new CallResult.Refused(RefusalKind.LeaseLost)));
    }

    [Fact]
    public async Task A_refusal_at_the_bracket_stops_nothing()
    {
        StageWasm();
        EnabledInstance(WasmType);
        _manager.GetRunningInstanceIds(WasmType).Returns([Guid.NewGuid()]);
        _turns.RenewAsync(default!, default, default, default).ReturnsForAnyArgs(RenewResult.Renewed);
        _fenceCheck = RealFenceCheck();
        _manager.BeginSwapAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<IAsyncDisposable>>(_ => throw new PluginRollTurnRefusedException(RefusalKind.BudgetSpent));
        using var turn = PluginRollAmbientTurn.Begin(WasmType, Guid.NewGuid(), Guid.NewGuid());

        var outcome = await Activate(WasmType);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        outcome.Reason.Should().Contain(PluginRollTurnRefusedException.Describe(RefusalKind.BudgetSpent));
        await _manager.DidNotReceiveWithAnyArgs().StopInstanceWithResultAsync(default, default);
        await _manager.DidNotReceiveWithAnyArgs().StartInstanceWithResultAsync(default, default);
    }

    [Fact]
    public async Task Before_each_start_only_stopping_is_checked()
    {
        StageWasm();
        var running = Guid.NewGuid();
        var first = EnabledInstance(WasmType);
        var second = EnabledInstance(WasmType);
        _manager.GetRunningInstanceIds(WasmType).Returns([running]);
        _turns.RenewAsync(default!, default, default, default).ReturnsForAnyArgs(RenewResult.Renewed, RenewResult.LeaseLost);
        _fenceCheck = RealFenceCheck();
        using var turn = PluginRollAmbientTurn.Begin(WasmType, Guid.NewGuid(), Guid.NewGuid());

        var outcome = await Activate(WasmType);

        outcome.Verdict.Should().Be(ActivationVerdict.Succeeded);
        outcome.Calls.Should().Contain(new ActivationCall(CallKind.Start, new FaultSubject.Instance(first), new CallResult.Ok(Target)))
            .And.Contain(new ActivationCall(CallKind.Start, new FaultSubject.Instance(second), new CallResult.Ok(Target)));
        await _turns.ReceivedWithAnyArgs(1).RenewAsync(default!, default, default, default);
    }

    [Fact]
    public async Task Stopping_before_a_start_skips_it_as_refused_stopping()
    {
        StageWasm();
        var running = Guid.NewGuid();
        var enabled = EnabledInstance(WasmType);
        _manager.GetRunningInstanceIds(WasmType).Returns([running]);
        _turns.RenewAsync(default!, default, default, default).ReturnsForAnyArgs(RenewResult.Renewed);
        _manager.StopInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            _stopping.Cancel();
            return new CallResult.Stopped();
        });
        _fenceCheck = RealFenceCheck();
        var records = Records();
        using var turn = PluginRollAmbientTurn.Begin(WasmType, Guid.NewGuid(), Guid.NewGuid());

        var outcome = await Activate(WasmType, records);

        outcome.Calls.Should().Contain(new ActivationCall(
            CallKind.Start, new FaultSubject.Instance(enabled), new CallResult.Refused(RefusalKind.Stopping)));
        await _manager.DidNotReceiveWithAnyArgs().StartInstanceWithResultAsync(default, default);
        outcome.Verdict.Should().Be(ActivationVerdict.Interrupted);
    }

    private IPluginRollFenceCheck RealFenceCheck()
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        return new PluginRollFenceCheck(
            lifetime, _turns, Options.Create(new PluginRollOptions()), new PluginRollMonotonicClock(TimeProvider.System));
    }

    private void StageNative()
    {
        var dir = StageDir();
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName),
            $$"""{"pluginTypeId":"{{NativeType}}","loader":"native","dllAssetName":"plugin.dll","version":"{{Target}}"}""");
    }

    private void StageWasm()
    {
        var dir = StageDir();
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName),
            $$"""{"pluginTypeId":"{{WasmType}}","loader":"wasm","moduleAssetName":"module.wasm","abiVersion":"1.0.0"}""");
    }

    private string StageDir()
    {
        var dir = Path.Combine(_root, _repositoryId.ToString("D"), Target);
        Directory.CreateDirectory(dir);
        _rePull.EnsureArtifactPresentAsync(_repositoryId, Target, Arg.Any<CancellationToken>()).Returns(dir);
        return dir;
    }

    private Guid EnabledInstance(string pluginTypeId)
    {
        var id = Guid.NewGuid();
        _enabled.Enable(pluginTypeId, id);
        return id;
    }

    private Task<ActivationOutcome> Activate(string pluginTypeId, PluginRuntimeRecords? records = null) =>
        Installer(records ?? Records()).EnsureLocalAndActivateAsync(
            new PluginInstallEvent(_repositoryId.ToString("D"), pluginTypeId, Target, "Native", "replica-b"),
            CancellationToken.None);

    private WasmHotInstaller Installer(PluginRuntimeRecords? records = null) =>
        new(
            _wasmRegistrar,
            _manager,
            Substitute.For<IAutomationTriggerReloader>(),
            _enabled,
            _rePull,
            _nativeRegistrar,
            _registry,
            _scopeFactory,
            _fenceCheck,
            NullLogger<WasmHotInstaller>.Instance,
            records ?? Records());

    private static PluginRegistry EmptyRegistry() => new(
        new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    private PluginRuntimeRecords Records()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        return new PluginRuntimeRecords(
            _registry, new NativeBootLedger(), new SafeModeState(_safeMode, _safeMode ? "test" : null), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
    }

    private sealed class ThrowingBracket : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => throw new InvalidOperationException("lift");
    }
}
