using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.ReplicaStatus;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class PluginBootPassHungStartTests : PluginInstanceManagerExitTestBase
{
    private static readonly PluginInstanceRow EnabledRow = new(TypeId, true, 1);
    private static readonly TimeSpan StartWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly ScriptedRowStore _rows = new() { Cooperative = false };
    private readonly PluginStartupState _startup = new();
    private readonly FakeTimeProvider _clock = new();
    private readonly SignalingTimeProvider _bootTime;
    private readonly LevelLog<PluginHostedService> _log = new();
    private readonly Guid _first = Guid.NewGuid();
    private readonly Guid _second = Guid.NewGuid();
    private readonly Guid _third = Guid.NewGuid();
    private Task? _hungStart;
    private readonly TaskCompletionSource<Task> _stopAll = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PluginBootPassHungStartTests() => _bootTime = new SignalingTimeProvider(_clock);

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase("boot_hung_" + Guid.NewGuid().ToString("N")));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) => _rows;

    [Fact]
    public async Task A_start_still_running_after_the_wait_does_not_hold_the_next_instance_or_the_end_of_boot()
    {
        await using var rig = await StartBootAsync();

        _log.Entries.Should().NotContain(entry => entry.Level == LogLevel.Warning);
        _startup.IsSettled.Should().BeFalse("the pass is still waiting for the first instance");
        _clock.Advance(StartWait);

        var next = await _rows.NextReadAsync();
        next.Id.Should().Be(_second);
        next.Release(EnabledRow);
        await _startup.WaitSettledAsync(CancellationToken.None).WaitAsync(Bound);
        await _records.BootFinished.WaitAsync(Bound);

        rig.Manager.IsInstanceRunning(_second).Should().BeTrue();
        rig.Manager.IsInstanceRunning(_first).Should().BeFalse("its start has not returned");
        _log.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains(_first.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_hung_start_does_not_delay_the_other_instances_starts_and_boot_settles_after_one_wait()
    {
        var factory = new HangingFactory(_first, failAfterRelease: false);
        var manager = NewManager(factory);
        _rows.EnabledRows = [(_first, TypeId), (_second, TypeId)];
        var announcer = new ModuleSwapBootAnnouncer(
            Substitute.For<IModuleSwapReporter>(), _records, _startup, NullLogger<ModuleSwapBootAnnouncer>.Instance);
        var service = BootService(manager, PluginHostedService.DefaultStartParallelism);
        await service.StartAsync(CancellationToken.None).WaitAsync(Bound);
        await announcer.StartAsync(CancellationToken.None).WaitAsync(Bound);

        var reads = new[] { await _rows.NextReadAsync(), await _rows.NextReadAsync() };
        reads.Select(read => read.Id).Should().BeEquivalentTo([_first, _second], "both starts are requested without waiting for each other");
        foreach (var read in reads) read.Release(EnabledRow);
        await factory.Entered.Task.WaitAsync(Bound);
        await manager.SettledAsync(_second).WaitAsync(Bound);
        manager.IsInstanceRunning(_second).Should().BeTrue("its start did not wait for the hung one");
        _startup.IsSettled.Should().BeFalse("the hung start is still inside its wait");

        await _bootTime.WaitForTimerAsync(Bound);
        _clock.Advance(StartWait);
        await _startup.WaitSettledAsync(CancellationToken.None).WaitAsync(Bound);
        await _records.BootFinished.WaitAsync(Bound);

        factory.Dispose();
        await announcer.StopAsync(CancellationToken.None);
        await service.StopAsync(CancellationToken.None).WaitAsync(Bound);
    }

    [Fact]
    public async Task Once_boot_has_finished_the_recovery_sweep_starts_an_instance_the_boot_pass_never_saw()
    {
        await using var rig = await StartBootAsync();
        _clock.Advance(StartWait);
        (await _rows.NextReadAsync()).Release(EnabledRow);
        await _records.BootFinished.WaitAsync(Bound);

        _rows.EnabledRows = [(_first, TypeId), (_second, TypeId), (_third, TypeId)];
        var requested = await rig.Manager.RecoverEnabledInstancesAsync(CancellationToken.None).WaitAsync(Bound);

        requested.Should().Be(1, "the third is not running; the first is still starting and the second runs");
        var read = await _rows.NextReadAsync();
        read.Id.Should().Be(_third);
        read.Release(EnabledRow);
        await rig.Manager.SettledAsync(_third).WaitAsync(Bound);
        rig.Manager.IsInstanceRunning(_third).Should().BeTrue();
    }

    [Fact]
    public async Task A_start_that_completes_after_the_wait_leaves_its_instance_running()
    {
        await using var rig = await StartBootAsync();
        _clock.Advance(StartWait);
        (await _rows.NextReadAsync()).Release(EnabledRow);
        await _records.BootFinished.WaitAsync(Bound);

        rig.Factory.Release.TrySetResult();
        await rig.Manager.SettledAsync(_first).WaitAsync(Bound);

        rig.Manager.IsInstanceRunning(_first).Should().BeTrue();
    }

    [Fact]
    public async Task A_start_that_fails_after_the_wait_is_recorded_by_the_manager()
    {
        await using var rig = await StartBootAsync(failAfterRelease: true);
        _clock.Advance(StartWait);
        (await _rows.NextReadAsync()).Release(EnabledRow);
        await _records.BootFinished.WaitAsync(Bound);

        rig.Factory.Release.TrySetResult();
        await rig.Manager.SettledAsync(_first).WaitAsync(Bound);

        rig.Manager.IsInstanceRunning(_first).Should().BeFalse();
        _records.Get(_first)!.Status.Should().Be(InstanceStatus.Faulted);
    }

    [Fact]
    public async Task A_start_still_running_after_the_wait_is_reported_as_a_fault_until_it_succeeds()
    {
        await using var rig = await StartBootAsync(trackStarts: true);
        _clock.Advance(StartWait);
        (await _rows.NextReadAsync()).Release(EnabledRow);
        await _startup.WaitSettledAsync(CancellationToken.None).WaitAsync(Bound);

        var overdue = Collect(rig.Manager);
        overdue.PluginFaultsKnown.Should().BeTrue("the boot pass is done");
        overdue.FaultedPlugins.Should().ContainSingle(fault => fault.InstanceId == _first && fault.PluginTypeId == TypeId)
            .Which.Message.Should().Contain("30 s");

        rig.Factory.Release.TrySetResult();
        await _hungStart!.WaitAsync(Bound);

        Collect(rig.Manager).FaultedPlugins.Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_that_fails_after_the_wait_is_reported_once_with_the_managers_fault()
    {
        await using var rig = await StartBootAsync(failAfterRelease: true, trackStarts: true);
        _clock.Advance(StartWait);
        (await _rows.NextReadAsync()).Release(EnabledRow);
        await _startup.WaitSettledAsync(CancellationToken.None).WaitAsync(Bound);

        rig.Factory.Release.TrySetResult();
        await _hungStart!.WaitAsync(Bound).ContinueWith(_ => { }, TaskScheduler.Default);

        Collect(rig.Manager).FaultedPlugins.Should().ContainSingle(fault => fault.InstanceId == _first)
            .Which.Message.Should().NotContain("30 s");
    }

    [Fact]
    public async Task Stopping_the_host_while_a_start_is_still_hung_neither_hangs_nor_throws()
    {
        var rig = await StartBootAsync(trackStarts: true);
        using var shutdown = new CancellationTokenSource();

        var stop = rig.Service.StopAsync(shutdown.Token);
        var stopAll = await _stopAll.Task.WaitAsync(Bound);
        stopAll.IsCompleted.Should().BeFalse("the hung start still holds its instance's stop");
        await shutdown.CancelAsync();

        await stop.Invoking(task => task.WaitAsync(Bound)).Should().NotThrowAsync();
        await rig.DisposeAsync();
    }

    private ReeveStatusValues Collect(IPluginFaultSnapshot manager)
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("reeve-0");
        var section = new ReeveStatusSection(new ReplicaProcessIdentity(replica), new SafeModeState(false, null),
            manager, _startup, Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(), new SecretProviderHealthSnapshot(),
            new SecretDiagnosticsSnapshot(), new HeldUnitKinds(),
            new Reeve.Infrastructure.Configuration.Managed.ManagedConfigurationReporter(TimeProvider.System),
            new Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotDeclarations([]),
            new Reeve.Infrastructure.Plugins.PoolAbsenceRule(new Reeve.Infrastructure.Plugins.PluginRegistry(new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([])), new Reeve.Tests.Shared.FixedPoolAssignments(), NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.IPoolPresence>(), TimeProvider.System, Reeve.Tests.Shared.StartedHosts.StartedNow(TimeProvider.System), TestPoolLaunches.Child()),
            new Reeve.Infrastructure.Plugins.Pools.LocalHostedPools(NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.IPoolPresence>(), TestPoolLaunches.Child(), NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.IPoolPlacements>(), NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginInstanceManager>(), NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginAssemblyChangeStore>()));
        return section.Collect();
    }

    private async Task<Rig> StartBootAsync(bool failAfterRelease = false, bool trackStarts = false)
    {
        var factory = new HangingFactory(_first, failAfterRelease);
        var manager = NewManager(factory);
        _rows.EnabledRows = [(_first, TypeId), (_second, TypeId)];
        var announcer = new ModuleSwapBootAnnouncer(
            Substitute.For<IModuleSwapReporter>(), _records, _startup, NullLogger<ModuleSwapBootAnnouncer>.Instance);
        var service = BootService(trackStarts ? Tracking(manager) : manager);

        await service.StartAsync(CancellationToken.None).WaitAsync(Bound);
        await announcer.StartAsync(CancellationToken.None).WaitAsync(Bound);
        var firstRead = await _rows.NextReadAsync();
        firstRead.Id.Should().Be(_first);
        firstRead.Release(EnabledRow);
        await factory.Entered.Task.WaitAsync(Bound);
        await _bootTime.WaitForTimerAsync(Bound);
        _records.IsBootFinished.Should().BeFalse();
        return new Rig(manager, factory, service, announcer);
    }

    private IPluginInstanceManager Tracking(PluginInstanceManager manager)
    {
        var tracked = Substitute.For<IPluginInstanceManager>();
        tracked.StartInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var start = manager.StartInstanceAsync(call.Arg<Guid>(), call.Arg<CancellationToken>());
            if (call.Arg<Guid>() == _first)
                _hungStart = start;
            return start;
        });
        tracked.StopAllAsync(Arg.Any<CancellationToken>()).Returns(call =>
        {
            var stopAll = manager.StopAllAsync(call.Arg<CancellationToken>());
            _stopAll.TrySetResult(stopAll);
            return stopAll;
        });
        return tracked;
    }

    private PluginHostedService BootService(IPluginInstanceManager manager, int startParallelism = 1)
    {
        var scopes = EmptyInstallRecords.Scopes();
        var options = Options.Create(new PluginsOptions { PluginsDirectory = _root });
        return new PluginHostedService(
            manager, Registry,
            new WasmBootRegistrationActivator(Substitute.For<IWasmRegistrar>(), Registry, options,
                NullLogger<WasmBootRegistrationActivator>.Instance, scopes, _records),
            new PluginArtifactBootReconciler(scopes, Substitute.For<IPluginArtifactRePull>(), NullLogger<PluginArtifactBootReconciler>.Instance),
            new PluginOrphanArtifactBootReporter(
                new Reeve.Tests.Shared.Fakes.FakePluginInstallationRecords(), options, NullLogger<PluginOrphanArtifactBootReporter>.Instance),
            scopes, _rows, new SafeModeState(false, null), _startup, new FakePhase(ReplicaPhase.Serving), _bootTime, _log)
        {
            StartParallelism = startParallelism,
        };
    }

    private sealed class Rig(PluginInstanceManager manager, HangingFactory factory, PluginHostedService service,
        ModuleSwapBootAnnouncer announcer) : IAsyncDisposable
    {
        internal PluginInstanceManager Manager { get; } = manager;
        internal HangingFactory Factory { get; } = factory;
        internal PluginHostedService Service { get; } = service;

        public async ValueTask DisposeAsync()
        {
            Factory.Dispose();
            await announcer.StopAsync(CancellationToken.None);
            await Service.StopAsync(CancellationToken.None).WaitAsync(Bound);
        }
    }

    private sealed class HangingFactory(Guid hangingInstance, bool failAfterRelease) : IPluginFactory, IDisposable
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string PluginTypeId => TypeId;
        public string DisplayName => "Hang";
        public string Description => "A plugin that may never finish its start.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            new Plugin(instanceId == hangingInstance ? this : null, failAfterRelease);

        public void Dispose() => Release.TrySetResult();

        private sealed class Plugin(HangingFactory? hang, bool fail) : IReevePlugin
        {
            public async Task StartAsync(CancellationToken cancellationToken)
            {
                if (hang is null)
                    return;
                hang.Entered.TrySetResult();
                await hang.Release.Task;
                if (fail)
                    throw new InvalidOperationException("start failed late");
            }

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class SignalingTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
        private readonly SemaphoreSlim _created = new(0);

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            _created.Release();
            return timer;
        }

        public Task WaitForTimerAsync(TimeSpan timeout) => _created.WaitAsync(timeout);
    }
}
