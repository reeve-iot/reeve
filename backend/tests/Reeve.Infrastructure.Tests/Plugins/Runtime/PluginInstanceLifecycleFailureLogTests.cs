using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Tests.Plugins.Lifecycle;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginInstanceLifecycleFailureLogTests : PluginInstanceManagerExitTestBase
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);
    private const string AssemblyPath = "/plugins/acme.dll";
    private readonly string _database = "lifecycle_failure_logs_" + Guid.NewGuid().ToString("N");
    private readonly IPluginInstanceRowStore _rows = Substitute.For<IPluginInstanceRowStore>();
    private readonly RecordingLogger _logger = new();
    private readonly BudgetClock _clock = new(new FakeTimeProvider());
    private readonly FixedPaths _paths = new();

    public PluginInstanceLifecycleFailureLogTests()
    {
        _rows.LoadForStartAsync(_instanceId, Arg.Any<Reeve.Cluster.IGeneration?>(), Arg.Any<CancellationToken>())
            .Returns(new PluginInstanceRow(TypeId, true, 1));
        AssemblyPathsOverride = _paths;
        ManagerTimeProvider = _clock;
    }

    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) => _rows;

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_database));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance));
        services.AddScoped(_ => _audit);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    [Fact]
    public async Task A_stop_whose_plugin_dispose_throws_logs_the_exception_and_reports_failed_to_stop_with_the_running_version()
    {
        var manager = NewManager(new StubFactory { Plugin = new StubPlugin { DisposeThrows = new InvalidOperationException("dispose broke") } },
            logger: _logger);
        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Ok>();
        _logger.Clear();

        var result = await manager.StopInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.FailedToStop("dispose broke", Registered));
        _logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning
            && entry.Exception is InvalidOperationException
            && entry.Message == $"Disposing plugin instance {_instanceId} threw.");
        Occurrences().Should().ContainSingle(occurrence => occurrence.LatestReason == "dispose broke")
            .Which.Key.Subject.Should().Be(new FaultSubject.Instance(_instanceId));
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
    }

    [Fact]
    public async Task A_start_whose_assembly_cannot_be_hashed_logs_the_warning_with_the_exception_and_still_runs()
    {
        _paths.Selection = new PluginAssemblyPathSelection.Resolved(AssemblyPath, null, PinReadFailed: false);
        var hashes = Substitute.For<IPluginAssemblyHashes>();
        hashes.OfAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<string>(new IOException("the assembly file is gone")));
        var manager = NewManager(
            pooledTypes: new ScriptedPooledTypes((_, _) => new PooledTypeSelection.Selected(new StubFactory(), "2.0.0")),
            logger: _logger, assemblyHashes: hashes);

        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Ok>()
            .Which.Version.Should().Be("2.0.0");

        _logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning
            && entry.Exception is IOException
            && entry.Message == $"Could not compute SHA-256 for assembly {AssemblyPath}. SHA tracking will be populated after the next reload.");
        manager.LoadedAssemblyShas.Should().NotContainKey(AssemblyPath);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
    }

    [Fact]
    public async Task A_wasm_start_missing_a_required_field_is_logged_as_a_warning_when_it_first_faults()
    {
        var manager = NewManager(WasmFactoryRequiringWebhook(), logger: _logger);

        var reason = (await manager.StartInstanceWithResultAsync(_instanceId, default))
            .Should().BeOfType<CallResult.Failed>().Which.Reason;

        reason.Should().Contain("webhookUrl");
        _logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning
            && entry.Message == $"Plugin instance {_instanceId} ({TypeId}) was not started at {Registered}: {reason}");
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Faulted);
    }

    [Fact]
    public async Task A_wasm_start_repeating_the_same_missing_field_fault_is_logged_at_debug()
    {
        var manager = NewManager(WasmFactoryRequiringWebhook(), logger: _logger);
        var reason = (await manager.StartInstanceWithResultAsync(_instanceId, default))
            .Should().BeOfType<CallResult.Failed>().Which.Reason;
        _logger.Clear();

        (await manager.StartInstanceWithResultAsync(_instanceId, default)).Should().BeOfType<CallResult.Failed>()
            .Which.Reason.Should().Be(reason);

        var message = $"Plugin instance {_instanceId} ({TypeId}) was not started at {Registered}: {reason}";
        _logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Debug && entry.Message == message);
        _logger.Entries.Should().NotContain(entry => entry.Level == LogLevel.Warning && entry.Message == message);
    }

    [Fact]
    public async Task A_stop_of_an_unpublished_plugin_whose_stop_throws_is_logged_with_the_exception_and_the_plugin_is_still_disposed()
    {
        var manager = NewManager(logger: _logger);
        var plugin = new UnpublishedPlugin { StopThrows = new InvalidOperationException("stop broke") };

        await manager.StopAndDisposeUnpublishedPluginAsync(_instanceId, plugin, default);

        _logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning
            && entry.Exception is InvalidOperationException
            && entry.Message == $"Stopping an unpublished plugin instance {_instanceId} failed.");
        plugin.Disposes.Should().Be(1);
    }

    [Fact]
    public async Task A_stop_of_an_unpublished_plugin_that_overruns_is_logged_with_the_overrun_and_disposed_once_the_stop_returns()
    {
        var manager = NewManager(logger: _logger);
        var plugin = new BlockingPlugin();
        var budgetArmed = _clock.NextTimer(PluginInstanceManager.LifecycleCallBudget);

        var stop = manager.StopAndDisposeUnpublishedPluginAsync(_instanceId, plugin, default);
        await plugin.StopEntered.Task.WaitAsync(Guard);
        await budgetArmed.WaitAsync(Guard);
        _clock.Advance(PluginInstanceManager.LifecycleCallBudget);
        await stop.WaitAsync(Guard);

        _logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning
            && entry.Exception is PluginLifecycleOverrunException
            && entry.Message == $"Stopping an unpublished plugin instance {_instanceId} failed.");
        plugin.Disposes.Should().Be(0, "the plugin is disposed only once its abandoned stop returns");

        plugin.ReleaseStop.TrySetResult();
        await plugin.Disposed.Task.WaitAsync(Guard);
        plugin.Disposes.Should().Be(1);
    }

    private static WasmPluginFactoryProxy WasmFactoryRequiringWebhook() => new(
        TypeId, "/installed/lazy-dependency/3.0.0/plugin.wasm",
        new WasmPluginDescriptor(
            SchemaVersion: "1.0.0",
            WorkflowBlocks: Array.Empty<WasmBlockDescriptor>(),
            Kind: WasmPluginKind.NotificationSink,
            DisplayName: "Lazy",
            Description: "Sends notifications.",
            Category: "notification",
            ConfigSchema: new[] { new PluginConfigField("webhookUrl", "Webhook URL", PluginConfigFieldType.Text, true, false, null, null) },
            RequestedPermissions: new[] { PluginPermissions.HttpOutbound },
            RequestedDeviceTypes: Array.Empty<string>()),
        new PluginManifestPermissions(
            new[] { PluginPermissions.HttpOutbound },
            Array.Empty<string>(),
            Array.Empty<string>(),
            new[] { "*" }),
        Substitute.For<IWasmRuntime>());

    private sealed class UnpublishedPlugin : IReevePlugin
    {
        internal Exception? StopThrows { get; init; }
        internal int Disposes;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => StopThrows is null ? Task.CompletedTask : throw StopThrows;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposes);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FixedPaths : IPluginAssemblyPaths
    {
        public PluginAssemblyPathSelection Selection { get; set; } = new PluginAssemblyPathSelection.Missing(PinReadFailed: false);

        public PluginAssemblyPathSelection Resolve(string pluginTypeId) => Selection;

        public (string? Pin, bool ReadFailed) ReadPinnedInstalledVersion(string pluginTypeId) => (null, false);
    }
}
