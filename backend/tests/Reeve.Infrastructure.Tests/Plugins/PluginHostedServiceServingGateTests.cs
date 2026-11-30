using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginHostedServiceServingGateTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-serving-gate-" + Guid.NewGuid().ToString("N"));
    private readonly IPluginInstanceManager _manager = Substitute.For<IPluginInstanceManager>();
    private readonly IPluginInstanceRowStore _rows = Substitute.For<IPluginInstanceRowStore>();
    private readonly PluginStartupState _startup = new();
    private readonly Guid _first = Guid.NewGuid();
    private readonly Guid _second = Guid.NewGuid();

    public PluginHostedServiceServingGateTests()
    {
        Directory.CreateDirectory(_root);
        _rows.LoadEnabledAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<(Guid Id, string PluginTypeId)>>([(_first, "acme.driver"), (_second, "acme.driver")]));
        _manager.StartInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(ReplicaPhase.Starting)]
    [InlineData(ReplicaPhase.Loading)]
    [InlineData(ReplicaPhase.CatchingUp)]
    [InlineData(ReplicaPhase.Activated)]
    public async Task StartAsync_returns_and_no_instance_starts_before_the_replica_serves(ReplicaPhase before)
    {
        var phase = new FakePhase(before);
        var service = Service(phase);

        await service.StartAsync(CancellationToken.None).WaitAsync(Bound);
        await ParkedOnThePhaseAsync(phase);

        await _manager.DidNotReceiveWithAnyArgs().StartInstanceAsync(default, default);
        _startup.IsSettled.Should().BeFalse("the boot start has not run");
    }

    [Fact]
    public async Task Every_enabled_instance_starts_when_the_replica_first_serves()
    {
        var phase = new FakePhase(ReplicaPhase.CatchingUp);
        var service = Service(phase);
        await service.StartAsync(CancellationToken.None);
        await ParkedOnThePhaseAsync(phase);

        phase.Set(ReplicaPhase.Activated);
        await ParkedOnThePhaseAsync(phase);
        await _manager.DidNotReceiveWithAnyArgs().StartInstanceAsync(default, default);

        phase.Set(ReplicaPhase.Serving);
        await _startup.WaitSettledAsync(CancellationToken.None).WaitAsync(Bound);

        await _manager.Received(1).StartInstanceAsync(_first, Arg.Any<CancellationToken>());
        await _manager.Received(1).StartInstanceAsync(_second, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_replica_that_already_serves_starts_its_instances_at_once()
    {
        var service = Service(new FakePhase(ReplicaPhase.Serving));

        await service.StartAsync(CancellationToken.None);
        await _startup.WaitSettledAsync(CancellationToken.None).WaitAsync(Bound);

        await _manager.Received(1).StartInstanceAsync(_first, Arg.Any<CancellationToken>());
        await _manager.Received(1).StartInstanceAsync(_second, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Stopping_before_the_replica_serves_starts_nothing_and_returns()
    {
        var phase = new FakePhase(ReplicaPhase.Loading);
        var service = Service(phase);
        await service.StartAsync(CancellationToken.None);
        await ParkedOnThePhaseAsync(phase);

        await service.StopAsync(CancellationToken.None).WaitAsync(Bound);
        phase.Set(ReplicaPhase.Serving);

        await _manager.DidNotReceiveWithAnyArgs().StartInstanceAsync(default, default);
        await _manager.Received(1).StopAllAsync(Arg.Any<CancellationToken>());
        _startup.IsSettled.Should().BeFalse();
        phase.Waiting.Should().Be(0, "the wait on the phase ended with the stop");
    }

    [Fact]
    public async Task The_boot_is_not_finished_until_the_replica_served_and_the_start_pass_settled()
    {
        var phase = new FakePhase(ReplicaPhase.Loading);
        var service = Service(phase);
        var records = Records();
        var announcer = new Reeve.Infrastructure.Workloads.ModuleSwap.ModuleSwapBootAnnouncer(
            Substitute.For<Reeve.Infrastructure.Workloads.ModuleSwap.IModuleSwapReporter>(), records, _startup,
            NullLogger<Reeve.Infrastructure.Workloads.ModuleSwap.ModuleSwapBootAnnouncer>.Instance);

        await service.StartAsync(CancellationToken.None);
        await announcer.StartAsync(CancellationToken.None).WaitAsync(Bound);
        await ParkedOnThePhaseAsync(phase);
        records.IsBootFinished.Should().BeFalse("no instance has started, so the convergence and the roll must keep waiting");

        phase.Set(ReplicaPhase.Serving);
        await records.BootFinished.WaitAsync(Bound);

        _startup.IsSettled.Should().BeTrue();
        await announcer.StopAsync(CancellationToken.None);
    }

    private static async Task ParkedOnThePhaseAsync(FakePhase phase)
    {
        await Spin.UntilAsync(() => phase.Waiting != 0, Bound);
    }

    private PluginHostedService Service(IReplicaPhase phase)
    {
        var scopes = EmptyInstallRecords.Scopes();
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
            timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var options = Options.Create(new PluginsOptions { PluginsDirectory = _root });
        return new PluginHostedService(
            _manager, registry,
            new WasmBootRegistrationActivator(Substitute.For<IWasmRegistrar>(), registry, options,
                NullLogger<WasmBootRegistrationActivator>.Instance, scopes, Records(registry)),
            new PluginArtifactBootReconciler(scopes, Substitute.For<IPluginArtifactRePull>(), NullLogger<PluginArtifactBootReconciler>.Instance),
            new PluginOrphanArtifactBootReporter(
                new Reeve.Tests.Shared.Fakes.FakePluginInstallationRecords(), options, NullLogger<PluginOrphanArtifactBootReporter>.Instance),
            scopes, _rows, new SafeModeState(false, null), _startup, phase, TimeProvider.System, NullLogger<PluginHostedService>.Instance);
    }

    private PluginRuntimeRecords Records(PluginRegistry? registry = null)
    {
        registry ??= new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
            timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        return new PluginRuntimeRecords(
            registry, new NativeBootLedger(), new SafeModeState(false, null), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
    }
}
