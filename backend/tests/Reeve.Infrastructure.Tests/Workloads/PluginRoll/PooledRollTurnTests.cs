using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class PooledRollTurnTests : IDisposable
{
    private const string Type = "com.example.pooled";
    private const string Me = "replica-b";
    private const string Previous = "1.0.0";
    private const string Target = "2.0.0";
    private const string Repo = "aaaaaaaa-0000-0000-0000-000000000001";

    private readonly Guid _intent = Guid.NewGuid();
    private readonly Guid _instance = Guid.NewGuid();
    private readonly List<Guid> _others = [];
    private readonly InMemoryPluginRollTurns _db = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(120));
    private readonly FakeTimeProvider _managerTime = new();
    private readonly FakeTimeProvider _runnerTime = new();
    private readonly PluginRegistry _registry = new(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]));
    private readonly PluginRuntimeRecords _records;
    private readonly IPooledInstances _pool = Substitute.For<IPooledInstances>();
    private readonly TaskCompletionSource _ensured = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _artifact;

    public PooledRollTurnTests()
    {
        _records = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(_registry);
        _db.AdoptAsync(Type, _intent, Target, null, default).GetAwaiter().GetResult();
        RegisterFactory(Previous);
        _records.SetFinal(_instance, Type, Previous, InstanceStatus.Running);
        _pool.Owns(_instance).Returns(true);
        _artifact = Path.Combine(Path.GetTempPath(), "pooled-roll-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_artifact);
        File.WriteAllText(
            Path.Combine(_artifact, InstalledPluginManifest.FileName),
            $$"""{"pluginTypeId":"{{Type}}","minSdkVersion":"1.0.0","dllAssetName":"plugin.dll","version":"{{Target}}"}""");
    }

    public void Dispose()
    {
        Directory.Delete(_artifact, recursive: true);
    }

    [Fact]
    public async Task A_pooled_instance_the_pool_brings_to_the_new_build_lets_the_roll_turn_succeed()
    {
        _pool.When(pool => pool.Ensure()).Do(_ =>
        {
            _records.SetFinal(_instance, Type, Target, InstanceStatus.Running);
            _ensured.TrySetResult();
        });

        await Broadcaster().ProcessMessageAsync(TurnFor(Me), default).WaitAsync(TimeSpan.FromSeconds(10));

        var row = await _db.ReadAsync(Type, default);
        row!.Outcome.Should().Be("succeeded");
        _records.Read(Type).State.Should().Be(ReplicaTypeState.LoadedAt);
        _records.Read(Type).Version.Should().Be(Target);
    }

    [Fact]
    public async Task A_pooled_instance_the_pool_never_brings_to_the_new_build_fails_the_roll_turn_naming_the_reason()
    {
        _pool.When(pool => pool.Ensure()).Do(_ => _ensured.TrySetResult());

        var turn = Broadcaster().ProcessMessageAsync(TurnFor(Me), default);
        await _ensured.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _managerTime.Advance(PluginInstanceManager.SupervisedRunWait);
        await turn.WaitAsync(TimeSpan.FromSeconds(10));

        var row = await _db.ReadAsync(Type, default);
        row!.Outcome.Should().Be("failed");
        row.OutcomeReason.Should().Contain($"runs {Previous} in its pool, not {Target}");
    }

    [Fact]
    public async Task Pooled_instances_the_pool_never_brings_to_the_new_build_share_one_deadline()
    {
        var other = AddPooledInstance();
        var ensures = 0;
        var bothAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pool.When(pool => pool.Ensure()).Do(_ =>
        {
            if (Interlocked.Increment(ref ensures) == 2)
            {
                bothAsked.TrySetResult();
            }
        });

        var turn = Broadcaster().ProcessMessageAsync(TurnFor(Me), default);
        await bothAsked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _managerTime.Advance(PluginInstanceManager.SupervisedRunWait);
        await turn.WaitAsync(TimeSpan.FromSeconds(10));

        var row = await _db.ReadAsync(Type, default);
        row!.Outcome.Should().Be("failed");
        row.OutcomeReason.Should().Contain("in its pool");
        _records.Get(other)!.Version.Should().Be(Previous);
    }

    private Guid AddPooledInstance()
    {
        var id = Guid.NewGuid();
        _records.SetFinal(id, Type, Previous, InstanceStatus.Running);
        _pool.Owns(id).Returns(true);
        _others.Add(id);
        return id;
    }

    private void RegisterFactory(string version)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(Type);
        _registry.Register(factory, version);
    }

    private PluginInstallEvent TurnFor(string replicaId) => new(Repo, Type, Target, "leader", replicaId, _intent);

    private PluginInstallBroadcaster Broadcaster()
    {
        var manager = TestPluginInstanceManagers.Build(_records, pooled: _pool, registry: _registry, time: _managerTime);

        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(Guid.Parse(Repo), Target, Arg.Any<CancellationToken>()).Returns(_artifact);
        var registrar = Substitute.For<INativePluginTypeRegistrar>();
        registrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                RegisterFactory(Target);
                return new NativeRegisterOutcome(true, Type, null) { Result = new CallResult.Ok(Target) };
            });
        var enabled = new Reeve.Tests.Shared.Fakes.FakeEnabledPluginInstanceIds();
        enabled.Enable(Type, _instance);
        foreach (var other in _others)
        {
            enabled.Enable(Type, other);
        }
        var activator = new PluginInstallActivator(
            manager, enabled, rePull, registrar, _registry, Substitute.For<IServiceScopeFactory>(),
            NullLogger<PluginInstallActivator>.Instance, _records);

        var state = Substitute.For<IPluginRuntimeState>();
        state.Read(Type).Returns(_ => _records.Read(Type));
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(Me);
        PluginRollTurnRunner? runner = null;
        var broadcaster = new PluginInstallBroadcaster(
            replicaIdentity: identity,
            lockProvider: new FreeLocks(),
            activator: activator,
            logger: NullLogger<PluginInstallBroadcaster>.Instance,
            activationGate: new PluginTypeActivationGate(),
            clusterBus: new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus(),
            scopeFactory: null,
            runtimeRecords: _records,
            turnRunner: new Lazy<PluginRollTurnRunner>(() => runner!),
            installGate: new PluginInstallInFlight());
        runner = new PluginRollTurnRunner(
            identity, _records, broadcaster, activator, state, _db, Substitute.For<IPluginVersionPruner>(),
            new PluginRollTurnsInFlight(),
            Options.Create(new PluginRollOptions { TurnLeaseSeconds = 30, TurnBudgetSeconds = 300 }),
            new PluginRollMonotonicClock(_runnerTime), new Reeve.Infrastructure.Tests.Plugins.RecordingLogger<PluginRollTurnRunner>());
        return broadcaster;
    }

    private sealed class FreeLocks : IClusterMutexProvider
    {
        public Task<IClusterMutex?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<IClusterMutex?>(new Held(lockKey));

        private sealed class Held(string key) : IClusterMutex
        {
            public string Key => key;

            public string Token => "free";

            public CancellationToken Lost => CancellationToken.None;

            public TimeSpan RemainingValidity => TimeSpan.FromSeconds(27);

            public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
