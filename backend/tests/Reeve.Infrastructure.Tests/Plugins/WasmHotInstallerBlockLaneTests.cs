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

public sealed class WasmHotInstallerBlockLaneTests
{
    private const string TypeId = "acme.block";

    [Fact]
    public async Task Block_lane_starts_nothing_and_does_not_touch_the_trigger_reloader()
    {
        var registrar = Substitute.For<IWasmRegistrar>();
        registrar.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), Arg.Any<string?>(), Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new WasmRegisterOutcome(true, WasmPluginKind.Block, TypeId, null)));
        var manager = Substitute.For<IPluginInstanceManager>();
        var reloader = Substitute.For<IAutomationTriggerReloader>();

        var installer = new WasmHotInstaller(
            registrar, manager, reloader, new FakeEnabledPluginInstanceIds(),
            Substitute.For<IPluginArtifactRePull>(), Substitute.For<INativePluginTypeRegistrar>(),
            EmptyRegistry(), Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            Substitute.For<Reeve.Infrastructure.Workloads.PluginRoll.IPluginRollFenceCheck>(),
            NullLogger<WasmHotInstaller>.Instance, runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

        var manifest = new InstalledPluginManifest(TypeId, null, "/tmp/x",
            PluginLoaderKind.Wasm, "plugin.wasm", AbiVersion: "1.0.0");

        var result = await installer.RegisterAndActivateAsync(manifest, null, CancellationToken.None);

        result.Registered.Should().BeTrue();
        result.Kind.Should().Be(WasmPluginKind.Block);
        await manager.DidNotReceive().StartInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await manager.DidNotReceive().StopInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        reloader.DidNotReceive().RequestTypeRestartHere(Arg.Any<string>());
    }

    private static PluginRegistry EmptyRegistry() => new(
        new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
}
