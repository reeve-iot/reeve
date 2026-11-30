using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class WasmHotInstallerFactoryLaneTests
{
    private const string TypeId = "acme.sink";
    private const string Target = "2.0.0";

    private static InstalledPluginManifest WasmManifest() =>
        new(TypeId, DllAssetName: null, DirectoryPath: "/tmp/x",
            LoaderKind: PluginLoaderKind.Wasm, ModuleAssetName: "plugin.wasm", AbiVersion: "1.0.0");

    private static WasmRegisterOutcome Registered() =>
        new(true, WasmPluginKind.NotificationSink, TypeId, null)
        {
            Result = new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(Target),
        };

    private static (WasmHotInstaller Installer, IPluginInstanceManager Manager, FakeEnabledPluginInstanceIds Enabled)
        Build(WasmRegisterOutcome outcome, WasmPluginKind kind)
    {
        var enabled = new FakeEnabledPluginInstanceIds();
        var registrar = Substitute.For<IWasmRegistrar>();
        registrar.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), Arg.Any<string?>(), Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(outcome));

        var manager = Substitute.For<IPluginInstanceManager>();
        manager.BeginSwapAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IAsyncDisposable>(new CountingBracket(() => { })));
        var reloader = Substitute.For<IAutomationTriggerReloader>();

        var installer = new WasmHotInstaller(
            registrar, manager, reloader, enabled,
            Substitute.For<IPluginArtifactRePull>(), Substitute.For<INativePluginTypeRegistrar>(),
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            Substitute.For<Reeve.Infrastructure.Workloads.PluginRoll.IPluginRollFenceCheck>(),
            NullLogger<WasmHotInstaller>.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
        return (installer, manager, enabled);
    }

    [Fact]
    public async Task Factory_kind_starts_every_enabled_instance_of_its_own_type()
    {
        var outcome = new WasmRegisterOutcome(true, WasmPluginKind.NotificationSink, TypeId, null);
        var (installer, manager, enabled) = Build(outcome, WasmPluginKind.NotificationSink);

        var enabledA = Guid.NewGuid();
        var enabledB = Guid.NewGuid();
        var otherType = Guid.NewGuid();
        enabled.Enable(TypeId, enabledA, enabledB);
        enabled.Enable("other.type", otherType);

        var result = await installer.RegisterAndActivateAsync(WasmManifest(), null, CancellationToken.None);

        result.Registered.Should().BeTrue();
        await manager.Received(1).StartInstanceWithResultAsync(enabledA, Arg.Any<CancellationToken>());
        await manager.Received(1).StartInstanceWithResultAsync(enabledB, Arg.Any<CancellationToken>());
        await manager.DidNotReceive().StartInstanceWithResultAsync(otherType, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Factory_kind_brackets_every_instance_it_touches_including_the_ones_that_are_down()
    {
        var outcome = new WasmRegisterOutcome(true, WasmPluginKind.NotificationSink, TypeId, null);
        var (installer, manager, enabled) = Build(outcome, WasmPluginKind.NotificationSink);

        var replaced = Guid.NewGuid();
        var enabledButDown = Guid.NewGuid();
        var runningButDisabled = Guid.NewGuid();
        enabled.Enable(TypeId, replaced, enabledButDown);
        manager.GetRunningInstanceIds(TypeId).Returns([replaced, runningButDisabled]);

        await installer.RegisterAndActivateAsync(WasmManifest(), null, CancellationToken.None);

        await manager.Received(1).BeginSwapAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 3
                && ids.Contains(replaced) && ids.Contains(enabledButDown) && ids.Contains(runningButDisabled)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Factory_kind_keeps_the_swap_bracket_open_across_the_stops_and_the_starts()
    {
        var outcome = new WasmRegisterOutcome(true, WasmPluginKind.NotificationSink, TypeId, null);
        var (installer, manager, enabled) = Build(outcome, WasmPluginKind.NotificationSink);

        var replaced = Guid.NewGuid();
        enabled.Enable(TypeId, replaced);
        manager.GetRunningInstanceIds(TypeId).Returns([replaced]);

        var order = new List<string>();
        manager.BeginSwapAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(_ => { order.Add("swap:open"); return ValueTask.FromResult<IAsyncDisposable>(
                new CountingBracket(() => order.Add("swap:lift"))); });
        manager.StopInstanceWithResultAsync(replaced, Arg.Any<CancellationToken>())
            .Returns(_ => { order.Add("stop"); return Task.FromResult<Reeve.Infrastructure.Plugins.Runtime.CallResult>(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Stopped()); });
        manager.StartInstanceWithResultAsync(replaced, Arg.Any<CancellationToken>())
            .Returns(_ => { order.Add("start"); return Task.FromResult<Reeve.Infrastructure.Plugins.Runtime.CallResult>(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(null)); });

        await installer.RegisterAndActivateAsync(WasmManifest(), null, CancellationToken.None);

        order.Should().Equal(["swap:open", "stop", "start", "swap:lift"]);
    }

    [Fact]
    public async Task Factory_kind_lifts_the_swap_bracket_even_when_one_instance_refuses_to_start()
    {
        var outcome = new WasmRegisterOutcome(true, WasmPluginKind.NotificationSink, TypeId, null);
        var (installer, manager, enabled) = Build(outcome, WasmPluginKind.NotificationSink);

        var bad = Guid.NewGuid();
        enabled.Enable(TypeId, bad);
        manager.GetRunningInstanceIds(TypeId).Returns([bad]);

        var lifted = 0;
        manager.BeginSwapAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IAsyncDisposable>(new CountingBracket(() => lifted++)));
        manager.StartInstanceWithResultAsync(bad, Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Failed("this module will not start", null));

        await installer.RegisterAndActivateAsync(WasmManifest(), null, CancellationToken.None);

        lifted.Should().Be(1);
    }

    private sealed class CountingBracket(Action onDispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            onDispose();
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(WasmPluginKind.NotificationSink)]
    [InlineData(WasmPluginKind.HttpEndpoint)]
    [InlineData(WasmPluginKind.MqttSubscriber)]
    [InlineData(WasmPluginKind.DeviceDriver)]
    public async Task Every_factory_kind_goes_through_the_start_enabled_rows_activation(WasmPluginKind kind)
    {
        var outcome = new WasmRegisterOutcome(true, kind, TypeId, null);
        var (installer, manager, enabledIds) = Build(outcome, kind);

        var enabled = Guid.NewGuid();
        enabledIds.Enable(TypeId, enabled);

        var result = await installer.RegisterAndActivateAsync(WasmManifest(), null, CancellationToken.None);

        result.Registered.Should().BeTrue();
        result.Kind.Should().Be(kind);
        await manager.Received(1).StartInstanceWithResultAsync(enabled, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Factory_kind_stops_prior_running_instances_before_starting_on_replace()
    {
        var outcome = new WasmRegisterOutcome(true, WasmPluginKind.DeviceDriver, TypeId, null);
        var (installer, manager, enabledIds) = Build(outcome, WasmPluginKind.DeviceDriver);

        var running = Guid.NewGuid();
        manager.GetRunningInstanceIds(TypeId).Returns(new[] { running });

        var enabled = Guid.NewGuid();
        enabledIds.Enable(TypeId, enabled);

        await installer.RegisterAndActivateAsync(WasmManifest(), null, CancellationToken.None);

        await manager.Received(1).StopInstanceWithResultAsync(running, Arg.Any<CancellationToken>());
        await manager.Received(1).StartInstanceWithResultAsync(enabled, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_registration_ok_and_every_start_ok_is_a_succeeded_outcome()
    {
        var outcome = Registered();
        var (installer, manager, enabled) = Build(outcome, WasmPluginKind.NotificationSink);

        enabled.Enable(TypeId, Guid.NewGuid(), Guid.NewGuid());
        manager.StartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(Target));

        var activation = await installer.RegisterAndActivateWithOutcomeAsync(WasmManifest(), Target, CancellationToken.None);

        activation.Registration.Registered.Should().BeTrue();
        activation.Outcome.Verdict.Should().Be(
            Reeve.Infrastructure.Plugins.Runtime.ActivationVerdict.Succeeded,
            "a registration at the target plus every enabled start at it is what a usable install looks like");
    }

    [Fact]
    public async Task A_failed_start_after_a_successful_registration_is_a_failed_outcome()
    {
        var outcome = Registered();
        var (installer, manager, enabledIds) = Build(outcome, WasmPluginKind.NotificationSink);

        var enabled = Guid.NewGuid();
        enabledIds.Enable(TypeId, enabled);
        manager.StartInstanceWithResultAsync(enabled, Arg.Any<CancellationToken>())
            .Returns(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Failed("boom", Target));

        var activation = await installer.RegisterAndActivateWithOutcomeAsync(WasmManifest(), Target, CancellationToken.None);

        activation.Outcome.Verdict.Should().Be(Reeve.Infrastructure.Plugins.Runtime.ActivationVerdict.Failed);
        activation.Outcome.Reason.Should().Contain("boom",
            "the failed start is the reason the committed version is not active here");
        activation.Registration.Registered.Should().BeTrue(
            "only the start failed; the registration still put this version in the registry");
    }

    [Fact]
    public async Task A_declined_registration_is_a_failed_outcome_that_carries_the_decline()
    {
        var declined = new WasmRegisterOutcome(false, WasmPluginKind.NotificationSink, TypeId, "echo_mismatch")
        {
            Result = new Reeve.Infrastructure.Plugins.Runtime.CallResult.Failed("echo_mismatch", Target) { RepeatsOnBoot = true },
        };
        var (installer, _, _) = Build(declined, WasmPluginKind.NotificationSink);

        var activation = await installer.RegisterAndActivateWithOutcomeAsync(WasmManifest(), Target, CancellationToken.None);

        activation.Registration.Registered.Should().BeFalse();
        activation.Outcome.Calls.Should().ContainSingle(
            "a declined registration activates no instance, so its call is the whole outcome");
        activation.Outcome.Calls[0].Result.Should().Be(declined.Result,
            "the classifier reads the result the registrar produced, not a restatement of it");
        activation.Outcome.Verdict.Should().Be(Reeve.Infrastructure.Plugins.Runtime.ActivationVerdict.Failed);
    }

    [Fact]
    public async Task A_swap_bracket_that_cannot_be_taken_is_a_failed_outcome()
    {
        var outcome = Registered();
        var (installer, manager, enabled) = Build(outcome, WasmPluginKind.NotificationSink);

        enabled.Enable(TypeId, Guid.NewGuid());
        manager.BeginSwapAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<IAsyncDisposable>>(_ => throw new InvalidOperationException("no bracket"));

        var activation = await installer.RegisterAndActivateWithOutcomeAsync(WasmManifest(), Target, CancellationToken.None);

        activation.Outcome.Verdict.Should().Be(Reeve.Infrastructure.Plugins.Runtime.ActivationVerdict.Failed);
        activation.Outcome.Reason.Should().Contain("swap bracket",
            "an un-takeable bracket means the instances were never reloaded to the committed version");
    }

    [Fact]
    public async Task A_declined_register_activates_nothing()
    {
        var outcome = new WasmRegisterOutcome(false, WasmPluginKind.NotificationSink, TypeId, "abi_unsupported");
        var (installer, manager, enabled) = Build(outcome, WasmPluginKind.NotificationSink);
        enabled.Enable(TypeId, Guid.NewGuid());

        var result = await installer.RegisterAndActivateAsync(WasmManifest(), null, CancellationToken.None);

        result.Registered.Should().BeFalse();
        result.DeclineReason.Should().Be("abi_unsupported");
        await manager.DidNotReceive().StartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    private static PluginRegistry EmptyRegistry() => new(
        new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
}
