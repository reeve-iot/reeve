using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class WasmHotInstallerTriggerLaneTests
{
    private const string TypeId = "acme.trigger";

    private static InstalledPluginManifest WasmManifest() =>
        new(TypeId, DllAssetName: null, DirectoryPath: "/tmp/x",
            LoaderKind: PluginLoaderKind.Wasm, ModuleAssetName: "plugin.wasm", AbiVersion: "1.0.0");

    [Fact]
    public async Task Trigger_lane_requests_a_type_restart_and_a_sync_but_starts_no_instances()
    {
        var registrar = Substitute.For<IWasmRegistrar>();
        registrar.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), Arg.Any<string?>(), Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new WasmRegisterOutcome(true, WasmPluginKind.Trigger, TypeId, null)));
        var manager = Substitute.For<IPluginInstanceManager>();
        var reloader = Substitute.For<IAutomationTriggerReloader>();

        var installer = new WasmHotInstaller(
            registrar, manager, reloader, new FakeEnabledPluginInstanceIds(),
            Substitute.For<IPluginArtifactRePull>(), Substitute.For<INativePluginTypeRegistrar>(),
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            Substitute.For<Reeve.Infrastructure.Workloads.PluginRoll.IPluginRollFenceCheck>(),
            NullLogger<WasmHotInstaller>.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

        var result = await installer.RegisterAndActivateAsync(WasmManifest(), null, CancellationToken.None);

        result.Registered.Should().BeTrue();
        reloader.Received(1).RequestTypeRestartHere(TypeId);
        await manager.DidNotReceive().StartInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    private static PluginRegistry EmptyRegistry() => new(
        new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
}
