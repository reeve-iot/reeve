using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Reload;

[Collection("InfrastructureIntegration")]
public sealed class ReloadGuardBracketTests
{
    private const string PluginTypeId = "plugin.test";

    [Fact]
    public async Task A_reload_holds_the_bracket_from_before_the_stop_until_after_the_instance_is_remade()
    {
        var databaseName = "reload_bracket_" + Guid.NewGuid().ToString("N");
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var instanceId = await RunningInstanceAsync(db);
        var log = new List<string>();
        var guard = new RecordingGuard(log);
        var manager = NewInstanceManager(databaseName, guard, log, out _);
        await manager.StartInstanceAsync(instanceId, default);
        log.Clear();

        await manager.ReloadPluginInstanceAsync(instanceId, default);

        log.Should().Equal(["guard:begin", "plugin:stop", "plugin:create", "guard:dispose"]);
        guard.Begun.Should().Equal([instanceId], "the seam is entered once, for the instance being reloaded");
        guard.OpenWhenBegun.Should().Be(0, "nothing may still be bracketed once the reload returns");
        guard.Disposed.Should().Be(1);
    }

    [Fact]
    public async Task A_reload_that_fails_to_remake_the_instance_still_lifts_the_bracket()
    {
        var databaseName = "reload_bracket_" + Guid.NewGuid().ToString("N");
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var instanceId = await RunningInstanceAsync(db);
        var log = new List<string>();
        var guard = new RecordingGuard(log);
        var manager = NewInstanceManager(databaseName, guard, log, out var factory);
        await manager.StartInstanceAsync(instanceId, default);
        factory.OnCreate = () => throw new InvalidOperationException("the new assembly will not construct");

        await manager.Invoking(m => m.ReloadPluginInstanceAsync(instanceId, default))
            .Should().ThrowAsync<InvalidOperationException>();

        guard.Disposed.Should().Be(1);
        guard.OpenWhenBegun.Should().Be(0);
    }

    [Fact]
    public async Task A_restart_holds_the_bracket_from_before_the_stop_until_after_the_instance_is_remade()
    {
        var databaseName = "reload_bracket_" + Guid.NewGuid().ToString("N");
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var instanceId = await RunningInstanceAsync(db);
        var log = new List<string>();
        var guard = new RecordingGuard(log);
        var manager = NewInstanceManager(databaseName, guard, log, out _);
        await manager.StartInstanceAsync(instanceId, default);
        log.Clear();

        await manager.RestartInstanceAsync(instanceId, default);

        log.Should().Equal(["guard:begin", "plugin:stop", "plugin:create", "guard:dispose"]);
        guard.Begun.Should().Equal([instanceId]);
        guard.OpenWhenBegun.Should().Be(0, "nothing may still be bracketed once the restart returns");
        guard.Disposed.Should().Be(1);
    }

    [Fact]
    public async Task A_restart_whose_start_throws_still_lifts_the_bracket_and_tells_the_caller()
    {
        var databaseName = "reload_bracket_" + Guid.NewGuid().ToString("N");
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var instanceId = await RunningInstanceAsync(db);
        var log = new List<string>();
        var guard = new RecordingGuard(log);
        var manager = NewInstanceManager(databaseName, guard, log, out var factory);
        await manager.StartInstanceAsync(instanceId, default);
        factory.OnCreate = () => throw new InvalidOperationException("the new config will not construct");

        await manager.Invoking(m => m.RestartInstanceAsync(instanceId, default))
            .Should().ThrowAsync<InvalidOperationException>();

        guard.Disposed.Should().Be(1);
        guard.OpenWhenBegun.Should().Be(0);
    }

    [Fact]
    public async Task A_restart_of_an_instance_that_is_not_running_is_a_start_and_still_brackets()
    {
        var databaseName = "reload_bracket_" + Guid.NewGuid().ToString("N");
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var instanceId = await RunningInstanceAsync(db);
        var log = new List<string>();
        var guard = new RecordingGuard(log);
        var manager = NewInstanceManager(databaseName, guard, log, out _);

        await manager.RestartInstanceAsync(instanceId, default);

        log.Should().Equal(["guard:begin", "plugin:create", "guard:dispose"]);
        guard.Disposed.Should().Be(1);
    }

    [Fact]
    public async Task A_refused_reload_inside_a_turn_is_a_refused_call_and_leaves_the_old_instance_running()
    {
        var databaseName = "reload_bracket_" + Guid.NewGuid().ToString("N");
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var instanceId = await RunningInstanceAsync(db);
        var log = new List<string>();
        var guard = new RecordingGuard(log) { RefuseWith = Reeve.Infrastructure.Plugins.Runtime.RefusalKind.LeaseLost };
        var manager = NewInstanceManager(databaseName, guard, log, out _);
        await manager.StartInstanceAsync(instanceId, default);
        log.Clear();

        var result = await manager.ReloadPluginInstanceWithResultAsync(instanceId, default);

        result.Should().Be(new Reeve.Infrastructure.Plugins.Runtime.CallResult.Refused(
            Reeve.Infrastructure.Plugins.Runtime.RefusalKind.LeaseLost));
        log.Should().BeEmpty("nothing was stopped or remade");
        manager.GetRunningInstanceIds(PluginTypeId).Should().Contain(instanceId);
    }

    private static async Task<Guid> RunningInstanceAsync(ReeveDbContext db)
    {
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new Reeve.Domain.Entities.PluginInstance(
            instanceId, PluginTypeId, "Running", true, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();
        return instanceId;
    }

    private static PluginInstanceManager NewInstanceManager(
        string databaseName,
        IPluginReloadGuard guard,
        List<string> log,
        out TrivialFactory factory)
    {
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o
            .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(databaseName))
            .UseTimescaleDb());
        services.AddScoped(_ => Substitute.For<Reeve.Application.Auditing.IAuditWriter>());
        services.AddSingleton(Reeve.Tests.Shared.IngestViewCaching.Standalone(new TestClock(DateTimeOffset.UtcNow)));
        services.AddScoped(sp => Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            sp.GetRequiredService<ReeveDbContext>(), TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance));

        factory = new TrivialFactory(log);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [PluginTypeId] = factory },
            new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var serviceScopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        return new PluginInstanceManager(
            registry,
            Options.Create(new PluginsOptions()),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            serviceScopeFactory,
            NullLoggerFactory.Instance,
            Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            Substitute.For<Reeve.Application.Abstractions.ISystemClock>(),
            NullLogger<PluginInstanceManager>.Instance,
            TestDomainMetrics.Create(),
            Substitute.For<Reeve.Application.Plugins.Validation.IPluginPreflightValidator>(),
            new NoOpCompatibilityEnforcer(),
            systemAlertBus: null,
            reloadGuard: guard,
            instanceRows: new TablePluginInstanceRowStore(serviceScopeFactory),
            timeProvider: TimeProvider.System, eligibility: new Reeve.Infrastructure.Cluster.ReplicaEligibility(), generationGuard: PermissivePluginGenerationGuard.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(registry),
            assemblyPaths: new InstalledAssemblyPaths(Options.Create(new PluginsOptions()), serviceScopeFactory, Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance));

    }

    private sealed class RecordingGuard(List<string> log) : IPluginReloadGuard
    {
        private int open;

        public List<Guid> Begun { get; } = [];

        public int OpenWhenBegun { get; private set; }

        public int Disposed { get; private set; }

        public int RefuseAfter { get; init; } = -1;

        public bool FailLift { get; init; }

        public Reeve.Infrastructure.Plugins.Runtime.RefusalKind? RefuseWith { get; init; }

        public ValueTask<IAsyncDisposable> BeginAsync(Guid instanceId, CancellationToken cancellationToken)
        {
            if (Begun.Count == RefuseAfter) { throw new OperationCanceledException("the swap gave up here"); }
            if (RefuseWith is { } kind) { throw new Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnRefusedException(kind); }

            Begun.Add(instanceId);
            OpenWhenBegun = ++open;
            log.Add("guard:begin");
            return ValueTask.FromResult<IAsyncDisposable>(new Bracket(this, log));
        }

        private sealed class Bracket(RecordingGuard owner, List<string> log) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                owner.open--;
                owner.OpenWhenBegun = owner.open;
                owner.Disposed++;
                log.Add("guard:dispose");
                return owner.FailLift
                    ? ValueTask.FromException(new InvalidOperationException("this bracket will not lift"))
                    : ValueTask.CompletedTask;
            }
        }
    }

    private sealed class TrivialFactory(List<string> log) : IPluginFactory
    {
        public string PluginTypeId => ReloadGuardBracketTests.PluginTypeId;

        public string DisplayName => "Test";

        public string Description => "Starts, stops and reloads without touching anything.";

        public PluginCategory Category => PluginCategory.Input;

        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public Func<IReevePlugin>? OnCreate { get; set; }

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        {
            log.Add("plugin:create");
            return OnCreate?.Invoke() ?? new TrivialPlugin(log);
        }
    }

    private sealed class TrivialPlugin(List<string> log) : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            log.Add("plugin:stop");
            return Task.CompletedTask;
        }

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
