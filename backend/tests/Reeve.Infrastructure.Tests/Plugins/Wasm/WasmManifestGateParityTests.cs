using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmManifestGateParityTests
{
    private static string CreateWasmInstall(string root, string pluginTypeId, string module, string permissionsJson)
    {
        var dir = Path.Combine(root, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "1.0.0",
              "displayName": "Wasm",
              "loader": "wasm",
              "moduleAssetName": "{{module}}",
              "abiVersion": "1.0.0",
              "permissions": {{permissionsJson}},
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, module), [0x00, 0x61, 0x73, 0x6D]);
        return dir;
    }

    private static WasmRegistrar BuildRegistrar(IWasmRuntime runtime, PluginRegistry pluginRegistry) =>
        new(
            runtime,
            pluginRegistry,
            new WorkflowBlockRegistry(Array.Empty<IWorkflowBlockFactory>(), Array.Empty<IWorkflowBlockRegistration>()),
            new TriggerPluginRegistry(Array.Empty<ITriggerPluginFactory>(), Array.Empty<ITriggerPluginRegistration>()),
            Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            NullLoggerFactory.Instance,
            Options.Create(new PluginsOptions()),
            NullLogger<WasmRegistrar>.Instance,
            new Reeve.Tests.Shared.Fakes.FakeTargetableTypes(), TestTypeRegistry.Create(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

    private static PluginRegistry EmptyPluginRegistry() =>
        new(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
            new DiscoveryMatcherIndex(new List<DiscoveryMatcher>()),
            timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    [Fact]
    public async Task Gate_and_registrar_both_accept_a_well_formed_notification_sink()
    {
        var root = Path.Combine(Path.GetTempPath(), "GateParity_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var dir = CreateWasmInstall(root, "wasm-notify", "notify.wasm", "[\"http.outbound\"]");

        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink,
                RequestedPermissions: ["http.outbound"])));

        var gate = await WasmManifestGate.EvaluateAsync(
            InstalledPluginManifest.TryRead(dir)!, runtime, requireSignature: false,
            NullLogger.Instance, CancellationToken.None);
        gate.Passed.Should().BeTrue("the shared gate must accept a well-formed notification-sink");
        gate.Kind.Should().Be(WasmPluginKind.NotificationSink);

        var pluginRegistry = EmptyPluginRegistry();
        var outcome = await BuildRegistrar(runtime, pluginRegistry)
            .RegisterOrReplaceAsync(InstalledPluginManifest.TryRead(dir)!, null, CancellationToken.None);

        outcome.Registered.Should().Be(gate.Passed, "the registrar verdict must mirror the shared gate");
        outcome.Kind.Should().Be(WasmPluginKind.NotificationSink);
        pluginRegistry.Find("wasm-notify").Should().BeOfType<WasmPluginFactoryProxy>();
    }

    [Fact]
    public async Task Gate_and_registrar_both_reject_an_echo_overreach_with_the_same_reason()
    {
        var root = Path.Combine(Path.GetTempPath(), "GateParity_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var dir = CreateWasmInstall(root, "wasm-overreach", "over.wasm", "[\"http.outbound\"]");

        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink,
                RequestedPermissions: ["http.outbound", "devices.control"])));

        var gate = await WasmManifestGate.EvaluateAsync(
            InstalledPluginManifest.TryRead(dir)!, runtime, requireSignature: false,
            NullLogger.Instance, CancellationToken.None);
        gate.Passed.Should().BeFalse();
        gate.DeclineReason.Should().Be("echo_mismatch");

        var pluginRegistry = EmptyPluginRegistry();
        var outcome = await BuildRegistrar(runtime, pluginRegistry)
            .RegisterOrReplaceAsync(InstalledPluginManifest.TryRead(dir)!, null, CancellationToken.None);

        outcome.Registered.Should().BeFalse("the registrar runs the same gate and must reject it too");
        outcome.DeclineReason.Should().Be(gate.DeclineReason, "registrar must surface the gate's machine reason");
        pluginRegistry.Find("wasm-overreach").Should().BeNull();
    }

    [Fact]
    public async Task Gate_and_registrar_both_reject_an_unsupported_abi_without_loading_the_module()
    {
        var root = Path.Combine(Path.GetTempPath(), "GateParity_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var dir = Path.Combine(root, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), """
            {
              "pluginTypeId": "wasm-old-abi",
              "version": "1.0.0",
              "loader": "wasm",
              "moduleAssetName": "old.wasm",
              "abiVersion": "2.0.0",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, "old.wasm"), [0x00, 0x61, 0x73, 0x6D]);

        var gateRuntime = Substitute.For<IWasmRuntime>();
        var gate = await WasmManifestGate.EvaluateAsync(
            InstalledPluginManifest.TryRead(dir)!, gateRuntime, requireSignature: false,
            NullLogger.Instance, CancellationToken.None);
        gate.Passed.Should().BeFalse();
        gate.DeclineReason.Should().Be("unsupported_abi_version");
        gateRuntime.DidNotReceive().LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>());

        var hotRuntime = Substitute.For<IWasmRuntime>();
        var outcome = await BuildRegistrar(hotRuntime, EmptyPluginRegistry())
            .RegisterOrReplaceAsync(InstalledPluginManifest.TryRead(dir)!, null, CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        outcome.DeclineReason.Should().Be("unsupported_abi_version");
        hotRuntime.DidNotReceive().LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>());
    }
}
