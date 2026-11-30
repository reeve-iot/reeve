using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class BootWaitTests : IDisposable
{
    private const string TypeId = "acme.driver";
    private const string Version = "1.0.0";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _stopping = new();
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
    private readonly IClusterMutexProvider _locks = Substitute.For<IClusterMutexProvider>();
    private readonly IPluginInstallActivator _activator = Substitute.For<IPluginInstallActivator>();
    private readonly IWasmRegistryReconciler _reconciler = Substitute.For<IWasmRegistryReconciler>();
    private readonly PluginRuntimeRecords _records;
    private static readonly ActivationOutcome Activated = ActivationOutcome.Ran(Version, [], null, stopping: false);

    public BootWaitTests()
    {
        _records = Records(safeMode: false);
        _locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IClusterMutex?>(Substitute.For<IClusterMutex>()));
        _activator.EnsureLocalAndActivateAsync(default!, default).ReturnsForAnyArgs(Activated);
    }

    public void Dispose() => _stopping.Dispose();

    private Task BootWaitParkedAsync() =>
        Spin.UntilAsync(() => _records.BootWaiters == 1, because: "the boot wait was never reached");

    [Fact]
    public async Task A_peer_message_before_boot_finished_waits_for_it()
    {
        var apply = Broadcaster().ApplyInstallAsync(InstallEvent(), CancellationToken.None);

        await BootWaitParkedAsync();
        apply.IsCompleted.Should().BeFalse();
        await _locks.DidNotReceiveWithAnyArgs().TryAcquireAsync(default!, default);

        _records.MarkBootFinished();

        (await apply.WaitAsync(Bound)).Should().BeSameAs(Activated);
        await _locks.ReceivedWithAnyArgs(1).TryAcquireAsync(default!, default);
    }

    [Fact]
    public async Task The_wait_ends_at_stopping()
    {
        var apply = Broadcaster().ApplyInstallAsync(InstallEvent(), CancellationToken.None);
        await BootWaitParkedAsync();

        _stopping.Cancel();

        var outcome = await apply.WaitAsync(Bound);
        outcome.DidNotRun.Should().BeNull();
        outcome.Verdict.Should().Be(ActivationVerdict.Interrupted);
        await _locks.DidNotReceiveWithAnyArgs().TryAcquireAsync(default!, default);
        await _activator.DidNotReceiveWithAnyArgs().EnsureLocalAndActivateAsync(default!, default);
    }

    [Fact]
    public async Task A_cancellation_raised_because_stopping_began_mid_apply_is_an_interruption()
    {
        _records.MarkBootFinished();
        _locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns<IClusterMutex?>(_ =>
        {
            _stopping.Cancel();
            throw new OperationCanceledException();
        });

        var outcome = await Broadcaster().ApplyInstallAsync(InstallEvent(), CancellationToken.None).WaitAsync(Bound);

        outcome.Reason.Should().Be("cancelled before the activation ran");
        outcome.Verdict.Should().Be(ActivationVerdict.Interrupted);
    }

    [Fact]
    public async Task After_boot_has_finished_nothing_waits()
    {
        _records.MarkBootFinished();
        _stopping.Cancel();

        (await _records.WaitForBootAsync(CancellationToken.None).WaitAsync(Bound)).Should().BeTrue();
    }

    [Fact]
    public async Task A_caller_that_gives_up_the_wait_is_cancelled_not_stopped()
    {
        using var caller = new CancellationTokenSource();
        var wait = _records.WaitForBootAsync(caller.Token);

        caller.Cancel();

        await FluentActions.Awaiting(() => wait.WaitAsync(Bound)).Should().ThrowAsync<OperationCanceledException>();
    }


    [Fact]
    public async Task The_type_catch_up_waits_and_answers_not_loaded_when_stopped()
    {
        var applier = Substitute.For<IPluginInstallApplier>();
        var records = new FakePluginInstallationRecords();
        var resolve = Resolver(applier, records).ResolveAsync(TypeId, CancellationToken.None);

        await BootWaitParkedAsync();
        resolve.IsCompleted.Should().BeFalse();
        _stopping.Cancel();

        await FluentActions.Awaiting(() => resolve.WaitAsync(Bound)).Should().ThrowAsync<PluginTypeNotLoadedException>();
        records.Reads.Should().Be(0, "the catch-up claims nothing before boot has finished");
        await applier.DidNotReceiveWithAnyArgs().ApplyInstallAsync(default!, default);
    }

    [Fact]
    public async Task The_type_catch_up_resolves_once_boot_has_finished()
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(TypeId);
        var resolve = Resolver(Substitute.For<IPluginInstallApplier>(), new FakePluginInstallationRecords())
            .ResolveAsync(TypeId, CancellationToken.None);
        await BootWaitParkedAsync();
        _registry.TryRegister(factory, PluginFactoryOrigin.HotNativeInstall, Version).Should().BeTrue();

        _records.MarkBootFinished();

        (await resolve.WaitAsync(Bound)).Should().BeSameAs(factory);
    }

    [Fact]
    public async Task Boot_is_marked_finished_once_the_plugin_start_pass_has_settled()
    {
        var startup = new PluginStartupState();
        var announcer = Announcer(Substitute.For<IModuleSwapReporter>(), _records, startup);

        await announcer.StartAsync(CancellationToken.None);
        await Spin.UntilAsync(() => startup.SettleWaiters == 1, because: "the announcer never waited for the pass");
        _records.IsBootFinished.Should().BeFalse("the pass has not settled");

        startup.MarkSettled();

        await _records.BootFinished.WaitAsync(Bound);
        await announcer.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task In_safe_mode_boot_is_still_marked_finished()
    {
        var records = Records(safeMode: true);
        var startup = new PluginStartupState();
        startup.MarkSettled();

        await Announcer(Substitute.For<IModuleSwapReporter>(), records, startup).StartAsync(CancellationToken.None);

        await records.BootFinished.WaitAsync(Bound);
    }

    [Fact]
    public async Task Boot_is_marked_finished_before_the_announce()
    {
        var reporter = Substitute.For<IModuleSwapReporter>();
        var announced = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        reporter.AnnounceAllLoadedAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            announced.TrySetResult(_records.IsBootFinished);
            return Task.CompletedTask;
        });
        var startup = new PluginStartupState();
        startup.MarkSettled();

        await Announcer(reporter, _records, startup).StartAsync(CancellationToken.None);

        (await announced.Task.WaitAsync(Bound)).Should().BeTrue();
    }

    [Fact]
    public async Task Stopping_before_the_plugin_start_pass_settled_ends_the_wait_without_finishing_boot()
    {
        var announcer = Announcer(Substitute.For<IModuleSwapReporter>(), _records, new PluginStartupState());
        await announcer.StartAsync(CancellationToken.None);

        await announcer.StopAsync(CancellationToken.None).WaitAsync(Bound);

        _records.IsBootFinished.Should().BeFalse();
    }

    private static ModuleSwapBootAnnouncer Announcer(IModuleSwapReporter reporter, PluginRuntimeRecords records, PluginStartupState? startup = null) =>
        new(reporter, records, startup ?? new PluginStartupState(), NullLogger<ModuleSwapBootAnnouncer>.Instance);

    private PluginRuntimeRecords Records(bool safeMode)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        return new PluginRuntimeRecords(
            _registry, new NativeBootLedger(), new SafeModeState(safeMode, safeMode ? "test" : null), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
    }

    private PluginInstallBroadcaster Broadcaster()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("this-replica");
        return new PluginInstallBroadcaster(
            identity, _locks, _activator, NullLogger<PluginInstallBroadcaster>.Instance,
            new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            reconciler: _reconciler,
            runtimeRecords: _records,
            installGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight());
    }

    private PluginInstallEvent InstallEvent() =>
        new(Guid.NewGuid().ToString("D"), TypeId, Version, "Native", "peer");

    private InstalledPluginTypeResolver Resolver(IPluginInstallApplier applier, IPluginInstallationRecords records)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("this-replica");
        var options = Substitute.For<IOptionsMonitor<PluginsOptions>>();
        options.CurrentValue.Returns(new PluginsOptions { TypeCatchUpTimeout = TimeSpan.FromSeconds(5) });
        return new InstalledPluginTypeResolver(
            _registry, applier, records, identity, options, NullLogger<InstalledPluginTypeResolver>.Instance, _records,
            Substitute.For<Reeve.Infrastructure.Plugins.Cluster.IPluginTypeUpdateProbe>());
    }
}
