using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Application.Plugins;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.IntegrationTests;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginHostedServiceCancellationTests
{
    [Fact]
    public async Task Stopping_during_a_boot_start_does_not_log_error_or_warning()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = await StartAsync((_, token) =>
        {
            started.TrySetResult();
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            throw new OperationCanceledException(token);
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await host.Service.StopAsync(CancellationToken.None);

        host.Logger.Entries.Where(entry => entry.Level is LogLevel.Error or LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancellation_the_host_did_not_ask_for_still_logs_error()
    {
        var host = await StartAsync((_, _) => throw new OperationCanceledException());
        await host.Startup.WaitSettledAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        host.Logger.Entries.Count(entry => entry.Level == LogLevel.Error).Should().Be(1);
    }

    [Fact]
    public async Task Ordinary_start_failure_still_logs_error()
    {
        var host = await StartAsync((_, _) => throw new InvalidOperationException());
        await host.Startup.WaitSettledAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        host.Logger.Entries.Count(entry => entry.Level == LogLevel.Error).Should().Be(1);
    }

    [Fact]
    public async Task Start_returns_while_the_artifact_restore_is_still_running()
    {
        var restoring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var levels = new List<LogLevel>();
        await using var boot = await BootWithInstalledArtifactAsync(levels, async token =>
        {
            restoring.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "artifact";
        });

        await boot.Service.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await restoring.Task.WaitAsync(TimeSpan.FromSeconds(30));

        boot.Startup.IsSettled.Should().BeFalse("the instances start only after the restore");
        await boot.Service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        boot.Startup.IsSettled.Should().BeFalse();
        levels.Should().NotContain(level => level == LogLevel.Error || level == LogLevel.Warning);
    }

    [Fact]
    public async Task The_boot_pass_settles_after_the_artifact_restore_finishes()
    {
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var levels = new List<LogLevel>();
        await using var boot = await BootWithInstalledArtifactAsync(levels, _ =>
        {
            restored.TrySetResult();
            return Task.FromResult("artifact");
        });

        await boot.Service.StartAsync(CancellationToken.None);
        await boot.Startup.WaitSettledAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        restored.Task.IsCompleted.Should().BeTrue();
        await boot.Service.StopAsync(CancellationToken.None);
    }

    private sealed class InstalledArtifactBoot(PluginHostedService service, PluginStartupState startup, ReeveDbContext db, string root)
        : IAsyncDisposable
    {
        public PluginHostedService Service { get; } = service;
        public PluginStartupState Startup { get; } = startup;

        public async ValueTask DisposeAsync()
        {
            await db.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<InstalledArtifactBoot> BootWithInstalledArtifactAsync(
        List<LogLevel> levels, Func<CancellationToken, Task<string>> ensure)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var db = TestDbContextFactory.Create($"plugin-host-restore-{Guid.NewGuid():N}");
        db.PluginInstallations.Add(new PluginInstallation(Guid.NewGuid(), "test.plugin", "1.0.0", Guid.Empty, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(_ =>
        {
            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(ReeveDbContext)).Returns(db);
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            return scope;
        });
        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => ensure(call.Arg<CancellationToken>()));
        var pluginsOptions = Options.Create(new PluginsOptions { PluginsDirectory = root });
        var pluginRegistry = new PluginRegistry(new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(),
            new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var wasm = new WasmBootRegistrationActivator(Substitute.For<IWasmRegistrar>(), pluginRegistry, pluginsOptions,
            new RecordingLogger<WasmBootRegistrationActivator>(levels), scopes, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
        var startup = new PluginStartupState();
        var service = new PluginHostedService(Substitute.For<IPluginInstanceManager>(), pluginRegistry, wasm,
            new PluginArtifactBootReconciler(scopes, rePull, new RecordingLogger<PluginArtifactBootReconciler>(levels)),
            new PluginOrphanArtifactBootReporter(new EfPluginInstallationRecords(scopes), pluginsOptions,
                new RecordingLogger<PluginOrphanArtifactBootReporter>(levels)),
            scopes, new TablePluginInstanceRowStore(scopes), new SafeModeState(false, null), startup, new ServingReplicaPhase(),
            TimeProvider.System, new RecordingLogger<PluginHostedService>(levels));
        return new InstalledArtifactBoot(service, startup, db, root);
    }

    [Fact]
    public async Task Orphan_report_own_token_cancellation_stops_boot_without_warning_or_error()
    {
        var levels = await StartWithBootCancellationAsync(BootStage.OrphanReport);

        levels.Should().NotContain(level => level == LogLevel.Error || level == LogLevel.Warning);
    }

    [Fact]
    public async Task Wasm_activation_own_token_cancellation_stops_boot_without_warning_or_error()
    {
        var levels = await StartWithBootCancellationAsync(BootStage.WasmActivation);

        levels.Should().NotContain(level => level == LogLevel.Error || level == LogLevel.Warning);
    }

    private static async Task<List<LogLevel>> StartWithBootCancellationAsync(BootStage stage)
    {
        using var cancellation = new CancellationTokenSource();
        var levels = new List<LogLevel>();
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var bundledRoot = Path.Combine(root, "bundled");
        var installRoot = Path.Combine(root, "installed");
        Directory.CreateDirectory(bundledRoot);
        Directory.CreateDirectory(installRoot);

        try
        {
            await using var db = TestDbContextFactory.Create($"plugin-host-boot-cancel-{Guid.NewGuid():N}");
            db.PluginInstances.Add(new PluginInstance(Guid.NewGuid(), "test.plugin", "Test", true, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();

            var scopes = Substitute.For<IServiceScopeFactory>();
            scopes.CreateScope().Returns(_ =>
            {
                var provider = Substitute.For<IServiceProvider>();
                provider.GetService(typeof(ReeveDbContext)).Returns(db);
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(provider);
                return scope;
            });


            var pluginsOptions = Options.Create(new PluginsOptions
            {
                PluginsDirectory = bundledRoot,
                CustomPluginsDirectory = installRoot,
            });
            if (stage == BootStage.WasmActivation)
            {
                var wasmDir = Path.Combine(bundledRoot, "wasm", "1.0.0");
                Directory.CreateDirectory(wasmDir);
                await File.WriteAllTextAsync(Path.Combine(wasmDir, InstalledPluginManifest.FileName),
                    """{"pluginTypeId":"test.wasm","loader":"wasm","moduleAssetName":"test.wasm","version":"1.0.0"}""");
            }

            var registrar = Substitute.For<IWasmRegistrar>();
            registrar.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(call => CancelWasmRegistration(cancellation, call.Arg<CancellationToken>()));
            var pluginRegistry = new PluginRegistry(new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(),
                new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
            var wasm = new WasmBootRegistrationActivator(registrar, pluginRegistry, pluginsOptions, new RecordingLogger<WasmBootRegistrationActivator>(levels), scopes, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
            var artifactReconciler = new PluginArtifactBootReconciler(scopes, Substitute.For<IPluginArtifactRePull>(),
                new RecordingLogger<PluginArtifactBootReconciler>(levels));
            var orphanReporter = new PluginOrphanArtifactBootReporter(new EfPluginInstallationRecords(scopes), pluginsOptions,
                new RecordingLogger<PluginOrphanArtifactBootReporter>(levels));
            var service = new PluginHostedService(Substitute.For<IPluginInstanceManager>(), pluginRegistry, wasm, artifactReconciler,
                orphanReporter, scopes, new TablePluginInstanceRowStore(scopes), new SafeModeState(false, null), new PluginStartupState(), new ServingReplicaPhase(), TimeProvider.System, new RecordingLogger<PluginHostedService>(levels));

            if (stage == BootStage.OrphanReport)
                cancellation.Cancel();
            await service.StartAsync(cancellation.Token);
            return levels;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private enum BootStage
    {
        OrphanReport,
        WasmActivation,
    }

    private static Task<WasmRegisterOutcome> CancelWasmRegistration(
        CancellationTokenSource cancellation, CancellationToken token)
    {
        cancellation.Cancel();
        return Task.FromException<WasmRegisterOutcome>(new OperationCanceledException(token));
    }

    [Fact]
    public async Task A_boot_start_that_tried_every_enabled_instance_settles_the_plugin_start_even_when_one_failed()
    {
        var host = await StartAsync((_, _) => throw new InvalidOperationException());

        await host.Startup.WaitSettledAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        host.Startup.IsSettled.Should().BeTrue();
    }

    [Fact]
    public async Task A_boot_start_that_is_stopped_part_way_does_not_settle_the_plugin_start()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = await StartAsync((_, token) =>
        {
            started.TrySetResult();
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            throw new OperationCanceledException(token);
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await host.Service.StopAsync(CancellationToken.None);

        host.Startup.IsSettled.Should().BeFalse();
    }

    private sealed record Hosted(PluginHostedService Service, RecordingLogger<PluginHostedService> Logger, PluginStartupState Startup);

    private static async Task<Hosted> StartAsync(Action<Guid, CancellationToken> start)
    {
        var startup = new PluginStartupState();
        var db = TestDbContextFactory.Create($"plugin-host-cancel-{Guid.NewGuid():N}");
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "test.plugin", "Test", true, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(_ =>
        {
            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(ReeveDbContext)).Returns(db);
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            return scope;
        });
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.StartInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                start(instanceId, call.Arg<CancellationToken>());
                return Task.CompletedTask;
            });

        var pluginOptions = Options.Create(new PluginsOptions { PluginsDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")) });
        var pluginRegistry = new PluginRegistry(
            new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(),
            new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var registrar = Substitute.For<IWasmRegistrar>();
        var wasm = new WasmBootRegistrationActivator(registrar, pluginRegistry, pluginOptions, Microsoft.Extensions.Logging.Abstractions.NullLogger<WasmBootRegistrationActivator>.Instance, scopes, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
        var logger = new RecordingLogger<PluginHostedService>();
        var artifactReconciler = new PluginArtifactBootReconciler(scopes, Substitute.For<IPluginArtifactRePull>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginArtifactBootReconciler>.Instance);
        var orphanReporter = new PluginOrphanArtifactBootReporter(new EfPluginInstallationRecords(scopes), pluginOptions,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginOrphanArtifactBootReporter>.Instance);
        var service = new PluginHostedService(instanceManager, pluginRegistry, wasm, artifactReconciler, orphanReporter, scopes,
            new TablePluginInstanceRowStore(scopes), new SafeModeState(false, null), startup, new ServingReplicaPhase(), TimeProvider.System, logger);

        await service.StartAsync(CancellationToken.None);
        return new Hosted(service, logger, startup);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly ICollection<LogLevel>? _allLevels;

        public RecordingLogger(ICollection<LogLevel>? allLevels = null) => _allLevels = allLevels;

        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add(new LogEntry(logLevel));
            _allLevels?.Add(logLevel);
        }

        public sealed record LogEntry(LogLevel Level);
    }
}
