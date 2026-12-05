using System.Diagnostics.Metrics;
using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Reload;

namespace Reeve.Infrastructure.Tests.Plugins.Reload;

public sealed class DrainModeTests
{
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly Guid instanceId = Guid.NewGuid();
    private const string PluginTypeId = "drain-test-plugin";

    [Fact]
    public async Task TryCaptureDrainState_returns_sentinel_bytes_on_success()
    {
        var sentinel = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var drainable = new CooperativeDrainablePlugin(sentinel);

        var result = await InvokeTryCaptureDrainStateAsync(drainable);

        result.Should().NotBeNull();
        result.Should().Equal(sentinel, "the round-tripped bytes must match the sentinel");
    }

    [Fact]
    public async Task TryCaptureDrainState_returns_null_when_capture_returns_null()
    {
        var drainable = new CooperativeDrainablePlugin(null);

        var result = await InvokeTryCaptureDrainStateAsync(drainable);

        result.Should().BeNull("null capture means no state to carry");
    }

    [Fact]
    public async Task TryCaptureDrainState_throwing_plugin_returns_null()
    {
        var drainable = new ThrowingDrainablePlugin();

        var result = await InvokeTryCaptureDrainStateAsync(drainable);

        result.Should().BeNull("an exception in CaptureStateAsync must not propagate; reload must proceed");
    }

    [Fact]
    public async Task TryCaptureDrainState_throwing_plugin_emits_drain_failed_with_exception_reason()
    {
        var drainable = new ThrowingDrainablePlugin();
        var recordingAudit = new RecordingAuditWriterStub();

        await InvokeTryCaptureDrainStateAsync(drainable, auditWriterOverride: recordingAudit);

        recordingAudit.Entries.Should().ContainSingle(
            e => e.Action == "plugin.drain.failed",
            "plugin.drain.failed must be emitted when CaptureStateAsync throws");

        var entry = recordingAudit.Entries.First(e => e.Action == "plugin.drain.failed");
        var metadataJson = JsonSerializer.Serialize(entry.Metadata);
        metadataJson.Should().Contain("exception",
            "the reason field must be 'exception' when the plugin threw");
    }

    private async Task<byte[]?> InvokeTryCaptureDrainStateAsync(
        IPluginDrainable drainable,
        IAuditWriter? auditWriterOverride = null)
    {
        var effectiveAuditWriter = auditWriterOverride ?? auditWriter;

        var manager = CreateMinimalManager(effectiveAuditWriter);

        var method = typeof(PluginInstanceManager)
            .GetMethod("TryCaptureDrainStateAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("TryCaptureDrainStateAsync not found via reflection.");

        var task = (Task<byte[]?>)method.Invoke(manager, [instanceId, PluginTypeId, null, drainable, CancellationToken.None])!;
        return await task;
    }

    private static DomainMetrics CreateMetrics()
    {
        var factory = new NoOpMeterFactory();
        return new DomainMetrics(factory);
    }

    private static PluginInstanceManager CreateMinimalManager(IAuditWriter auditWriter)
    {
        var services = new ServiceCollection();
        services.AddScoped<IAuditWriter>(_ => auditWriter);
        var serviceProvider = services.BuildServiceProvider();
        var scopeFactory = serviceProvider.GetRequiredService<IServiceScopeFactory>();

        return new PluginInstanceManager(
            new PluginRegistry(
                new Dictionary<string, IPluginFactory>(),
                new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            scopeFactory,
            NullLoggerFactory.Instance,
            Substitute.For<IPluginHostServicesFactory>(),
            Substitute.For<IPluginSystemUserResolver>(),
            Substitute.For<Reeve.Application.Abstractions.ISystemClock>(),
            NullLogger<PluginInstanceManager>.Instance,
            CreateMetrics(),
            Substitute.For<Reeve.Application.Plugins.Validation.IPluginPreflightValidator>(),
            new NoOpCompatibilityEnforcer(),
            instanceRows: new TablePluginInstanceRowStore(scopeFactory),
            timeProvider: TimeProvider.System,
            eligibility: new Reeve.Infrastructure.Cluster.ReplicaEligibility(),
            generationGuard: PermissivePluginGenerationGuard.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            assemblyPaths: new InstalledAssemblyPaths(Microsoft.Extensions.Options.Options.Create(new PluginsOptions()), scopeFactory, Reeve.Application.Versioning.HostRuntimeVersion.Current, NullLogger<InstalledAssemblyPaths>.Instance), pooledTypes: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(), assemblyHashes: new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>.Instance));
    }

    private sealed class NoOpCompatibilityEnforcer : Reeve.Application.Versioning.ICompatibilityEnforcer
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

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        private readonly List<Meter> meters = [];
        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            meters.Add(meter);
            return meter;
        }
        public void Dispose() { foreach (var m in meters) m.Dispose(); }
    }

    private sealed class CooperativeDrainablePlugin(byte[]? state) : IPluginDrainable
    {
        public Task<byte[]?> CaptureStateAsync(CancellationToken ct) => Task.FromResult(state);
        public Task RestoreStateAsync(byte[] state, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class ThrowingDrainablePlugin : IPluginDrainable
    {
        public Task<byte[]?> CaptureStateAsync(CancellationToken ct)
            => throw new InvalidOperationException("Simulated capture failure for test.");

        public Task RestoreStateAsync(byte[] state, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class RecordingAuditWriterStub : IAuditWriter
    {
        private readonly List<AuditEntry> entries = new();
        public IReadOnlyList<AuditEntry> Entries => entries;

        public Task WriteAsync(AuditEntry entry, CancellationToken ct)
        {
            entries.Add(entry);
            return Task.CompletedTask;
        }
    }
}
