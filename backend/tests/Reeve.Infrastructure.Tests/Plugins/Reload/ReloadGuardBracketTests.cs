using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Reflection;
using System.Reflection.Emit;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Reload;

public sealed class ReloadGuardBracketTests
{
    private const string PluginTypeId = "plugin.test";

    [Fact]
    public async Task A_reload_of_an_instance_that_is_not_running_brackets_nothing()
    {
        var guard = new RecordingGuard([]);
        var manager = NewInstanceManager(guard, [], out _);

        await manager.Invoking(m => m.ReloadPluginInstanceAsync(Guid.NewGuid(), default))
            .Should().ThrowAsync<Reeve.Application.Plugins.PluginInstanceNotRunningException>();

        guard.Begun.Should().BeEmpty();
    }

    [Fact]
    public async Task Reload_refuses_a_newer_runtime_entry_audits_and_keeps_the_running_instance()
    {
        var root = Path.Combine(Path.GetTempPath(), "reeve-reload-framework-" + Guid.NewGuid().ToString("N"));
        var install = Path.Combine(root, "repo", "1.0.0");
        Directory.CreateDirectory(install);
        var runtimeMajor = HostRuntimeVersion.Current.Major;
        var entryPath = Path.Combine(install, "Reeve.Plugins.Future.dll");
        WriteTargetFrameworkAssembly(entryPath, runtimeMajor + 1);
        File.WriteAllText(Path.Combine(install, InstalledPluginManifest.FileName),
            "{\"pluginTypeId\":\"plugin.test\",\"version\":\"1.0.0\",\"dllAssetName\":\"Reeve.Plugins.Future.dll\"}");
        var log = new List<string>();
        var audit = Substitute.For<IAuditWriter>();
        using var services = new ServiceCollection().AddScoped(_ => audit).BuildServiceProvider();
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var runtimeRecords = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(registry);
        var manager = new PluginInstanceManager(
            registry, Options.Create(new PluginsOptions { PluginsDirectory = root }),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            new PluginDeviceOwnershipIndex(), services.GetRequiredService<IServiceScopeFactory>(), NullLoggerFactory.Instance,
            Substitute.For<IPluginHostServicesFactory>(), Substitute.For<IPluginSystemUserResolver>(),
            Substitute.For<Reeve.Application.Abstractions.ISystemClock>(), NullLogger<PluginInstanceManager>.Instance,
            new Reeve.Application.Telemetry.DomainMetrics(new NoOpMeterFactory()),
            Substitute.For<Reeve.Application.Plugins.Validation.IPluginPreflightValidator>(), new AllowAllCompatibilityEnforcer(),
            new TablePluginInstanceRowStore(services.GetRequiredService<IServiceScopeFactory>()), TimeProvider.System,
            new Reeve.Infrastructure.Cluster.ReplicaEligibility(),
            PermissivePluginGenerationGuard.Instance, runtimeRecords,
            new InstalledAssemblyPaths(Options.Create(new PluginsOptions { PluginsDirectory = root }), services.GetRequiredService<IServiceScopeFactory>(), new HostRuntimeVersion(runtimeMajor), NullLogger<InstalledAssemblyPaths>.Instance),
            NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance));
        var instanceId = Guid.NewGuid();
        var plugin = new TrivialPlugin(log);
        var factory = new TrivialFactory(log);
        var running = (System.Collections.Concurrent.ConcurrentDictionary<Guid,
            (IReevePlugin Plugin, InfrastructureDeviceEventSink EventSink, string PluginTypeId,
                string AssemblyPath, IPluginFactory Factory, IPluginHostServices HostServices, long Incarnation)>)
            typeof(PluginInstanceManager).GetField("runningPlugins", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        running[instanceId] = (plugin, null!, PluginTypeId, entryPath, factory, null!, 1);
        runtimeRecords.SetFinal(instanceId, PluginTypeId, "1.0.0", InstanceStatus.Running);

        try
        {
            var result = await manager.ReloadPluginInstanceWithResultAsync(instanceId, CancellationToken.None);

            result.Should().BeOfType<CallResult.Failed>()
                .Which.Reason.Should().Be("target_framework_unsupported: requires .NET " + (runtimeMajor + 1));
            audit.Received(1).WriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "plugin.load.rejected"), Arg.Any<CancellationToken>());
            manager.GetHostUpgradeRequired(instanceId).Should().Contain("requires .NET " + (runtimeMajor + 1));
            runtimeRecords.Occurrences.ForType(PluginTypeId).Should().ContainSingle()
                .Which.LatestReason.Should().Be("target_framework_unsupported");
            plugin.StopCount.Should().Be(0);
            running.Should().ContainKey(instanceId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void WriteTargetFrameworkAssembly(string path, int major)
    {
        var builder = new PersistedAssemblyBuilder(new AssemblyName("FuturePlugin"), typeof(object).Assembly);
        var constructor = typeof(System.Runtime.Versioning.TargetFrameworkAttribute).GetConstructor([typeof(string)])!;
        builder.SetCustomAttribute(new CustomAttributeBuilder(constructor, [$".NETCoreApp,Version=v{major}.0"]));
        builder.DefineDynamicModule("main");
        using var stream = File.Create(path);
        builder.Save(stream);
    }

    [Fact]
    public async Task A_swap_bracket_reaches_the_guard_once_per_instance_and_lifts_them_all()
    {
        var log = new List<string>();
        var guard = new RecordingGuard(log);
        var manager = NewInstanceManager(guard, log, out _);
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

        var swap = await manager.BeginSwapAsync(ids, default);
        guard.Begun.Should().Equal(ids);
        guard.OpenWhenBegun.Should().Be(3, "each instance being replaced needs its own standing fence");

        await swap.DisposeAsync();

        guard.Disposed.Should().Be(3);
        guard.OpenWhenBegun.Should().Be(0);
    }

    [Fact]
    public async Task A_swap_refused_part_way_through_lifts_the_brackets_it_already_took()
    {
        var log = new List<string>();
        var guard = new RecordingGuard(log) { RefuseAfter = 2 };
        var manager = NewInstanceManager(guard, log, out _);
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

        await manager.Invoking(m => m.BeginSwapAsync(ids, default).AsTask())
            .Should().ThrowAsync<OperationCanceledException>();

        guard.Disposed.Should().Be(2, "the two brackets taken before the refusal are lifted, not left standing");
        guard.OpenWhenBegun.Should().Be(0);
    }

    [Fact]
    public async Task A_swap_whose_unwind_also_fails_still_tells_the_caller_why_it_gave_up()
    {
        var log = new List<string>();
        var guard = new RecordingGuard(log) { RefuseAfter = 2, FailLift = true };
        var manager = NewInstanceManager(guard, log, out _);
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

        await manager.Invoking(m => m.BeginSwapAsync(ids, default).AsTask())
            .Should().ThrowAsync<OperationCanceledException>();

        guard.Disposed.Should().Be(2, "a bracket that refuses to lift does not stop the rest being attempted");
    }

    private static PluginInstanceManager NewInstanceManager(
        IPluginReloadGuard guard,
        List<string> log,
        out TrivialFactory factory)
    {
        factory = new TrivialFactory(log);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [PluginTypeId] = factory },
            new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

        return new PluginInstanceManager(
            registry,
            Options.Create(new PluginsOptions()),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            Substitute.For<IServiceScopeFactory>(),
            NullLoggerFactory.Instance,
            Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            Substitute.For<Reeve.Application.Abstractions.ISystemClock>(),
            NullLogger<PluginInstanceManager>.Instance,
            new Reeve.Application.Telemetry.DomainMetrics(new NoOpMeterFactory()),
            Substitute.For<Reeve.Application.Plugins.Validation.IPluginPreflightValidator>(),
            new AllowAllCompatibilityEnforcer(),
            systemAlertBus: null,
            reloadGuard: guard,
            instanceRows: new TablePluginInstanceRowStore(Substitute.For<IServiceScopeFactory>()),
            timeProvider: TimeProvider.System
        , eligibility: new Reeve.Infrastructure.Cluster.ReplicaEligibility(), generationGuard: PermissivePluginGenerationGuard.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(registry),
        assemblyPaths: new InstalledAssemblyPaths(Options.Create(new PluginsOptions()), Substitute.For<IServiceScopeFactory>(), Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance));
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
        public int StopCount { get; private set; }
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            StopCount++;
            log.Add("plugin:stop");
            return Task.CompletedTask;
        }

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class AllowAllCompatibilityEnforcer : Reeve.Application.Versioning.ICompatibilityEnforcer
    {
        public Reeve.Application.Versioning.CompatibilityEnforcementMode Mode
            => Reeve.Application.Versioning.CompatibilityEnforcementMode.Warn;

        public Reeve.Application.Versioning.CompatibilityDecision Evaluate(
            Reeve.Application.Versioning.CompatibilityRange range, out string? reason)
        {
            reason = null;
            return Reeve.Application.Versioning.CompatibilityDecision.Allowed;
        }
    }

    private sealed class NoOpMeterFactory : System.Diagnostics.Metrics.IMeterFactory
    {
        public System.Diagnostics.Metrics.Meter Create(System.Diagnostics.Metrics.MeterOptions options)
            => new(options);

        public void Dispose()
        {
        }
    }
}
