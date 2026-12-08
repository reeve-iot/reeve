using System.Reflection;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class ActivationBehindStaleStartLaneTests : PluginInstanceManagerExitTestBase
{
    private const string Previous = "4.0.0";
    private const string Target = "5.0.0";

    private readonly string _databaseName = "activation_lane_" + Guid.NewGuid().ToString("N");
    private readonly Guid _repositoryId = Guid.NewGuid();
    private ScriptedRowStore _rows = null!;

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_databaseName));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped(provider => Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory)
        => _rows ??= new ScriptedRowStore();

    [Fact]
    public async Task An_activation_start_that_joins_a_start_of_the_previous_build_ends_with_the_instance_on_the_target()
    {
        var previousPlugin = new GatedStartPlugin();
        var targetPlugin = new GatedStartPlugin();
        targetPlugin.ReleaseStart.TrySetResult();
        var manager = NewManager(new FixedFactory(previousPlugin), registeredAt: Previous);
        var id = Guid.NewGuid();
        var row = new PluginInstanceRow(TypeId, true, 1);

        var staleStart = manager.StartInstanceWithResultAsync(id, default);
        (await _rows.NextReadAsync()).Release(row);
        await previousPlugin.StartEntered.Task.WaitAsync(ScriptedRowStore.Guard);

        var activationJoined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activation = Installer(manager, new FixedFactory(targetPlugin), activationJoined, id)
            .EnsureLocalAndActivateAsync(
                new PluginInstallEvent(_repositoryId.ToString("D"), TypeId, Target, "Native", "replica-b"), CancellationToken.None);
        await activationJoined.Task.WaitAsync(ScriptedRowStore.Guard);
        previousPlugin.ReleaseStart.TrySetResult();
        (await staleStart.WaitAsync(ScriptedRowStore.Guard)).Should().Be(new CallResult.Ok(Previous));
        (await _rows.NextReadAsync()).Release(row);

        var outcome = await activation.WaitAsync(ScriptedRowStore.Guard);

        outcome.Verdict.Should().Be(ActivationVerdict.Succeeded, outcome.Reason);
        manager.GetPlugin(id).Should().BeSameAs(targetPlugin);
        previousPlugin.Stops.Should().Be(1);
    }

    private WasmHotInstaller Installer(
        PluginInstanceManager manager, IPluginFactory targetFactory, TaskCompletionSource activationJoined, Guid instanceId)
    {
        var dir = Path.Combine(_root, "artifact", Target);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName),
            $$"""{"pluginTypeId":"{{TypeId}}","loader":"native","minSdkVersion":"1.0.0","dllAssetName":"plugin.dll","version":"{{Target}}"}""");
        var rePull = Substitute.For<IPluginArtifactRePull>();
        rePull.EnsureArtifactPresentAsync(_repositoryId, Target, Arg.Any<CancellationToken>()).Returns(dir);

        var nativeRegistrar = Substitute.For<INativePluginTypeRegistrar>();
        nativeRegistrar.RegisterFromDirectoryAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Registry.TryRegister(targetFactory, PluginFactoryOrigin.HotNativeInstall, Target).Should().BeTrue();
                return new NativeRegisterOutcome(true, TypeId, null) { Result = new CallResult.Ok(Target) };
            });

        var enabled = new FakeEnabledPluginInstanceIds();
        enabled.Enable(TypeId, instanceId);

        var installations = Substitute.For<IPluginInstallationRecords>();
        installations.ReadAllAsync(Arg.Any<CancellationToken>()).Returns(
            [new PluginInstallation(_repositoryId, TypeId, Target, Guid.NewGuid(), DateTimeOffset.UnixEpoch)]);
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IPluginInstallationRecords)).Returns(installations);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(services);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        return new WasmHotInstaller(
            Substitute.For<IWasmRegistrar>(),
            SignallingInstances.Wrap(manager, activationJoined),
            Substitute.For<IAutomationTriggerReloader>(),
            enabled,
            rePull,
            nativeRegistrar,
            Registry,
            scopeFactory,
            Substitute.For<IPluginRollFenceCheck>(),
            NullLogger<WasmHotInstaller>.Instance,
            _records);
    }

    public class SignallingInstances : DispatchProxy
    {
        private IPluginInstanceManager _inner = null!;
        private TaskCompletionSource _startRequested = null!;

        internal static IPluginInstanceManager Wrap(IPluginInstanceManager inner, TaskCompletionSource startRequested)
        {
            var proxy = Create<IPluginInstanceManager, SignallingInstances>();
            var signalling = (SignallingInstances)(object)proxy;
            signalling._inner = inner;
            signalling._startRequested = startRequested;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = targetMethod!.Invoke(_inner, args);
            if (targetMethod.Name == nameof(IPluginInstanceManager.StartInstanceWithResultAsync))
                _startRequested.TrySetResult();
            return result;
        }
    }

    private sealed class FixedFactory(IReevePlugin plugin) : IPluginFactory
    {
        public string PluginTypeId => TypeId;
        public string DisplayName => "Fixed";
        public string Description => "Test factory that always creates the same plugin.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) => plugin;
    }

    private sealed class GatedStartPlugin : IReevePlugin
    {
        internal TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Stops;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            StartEntered.TrySetResult();
            await ReleaseStart.Task.WaitAsync(cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Stops);
            return Task.CompletedTask;
        }

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
