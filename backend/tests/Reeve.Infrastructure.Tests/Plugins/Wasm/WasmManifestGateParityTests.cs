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
              "minSdkVersion": "1.0.0",
              "moduleAssetName": "{{module}}",
              "abiVersion": "1.0.0",
              "permissions": {{permissionsJson}},
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, module), [0x00, 0x61, 0x73, 0x6D]);
        return dir;
    }

    private static WasmRegistrar BuildRegistrar(
        IWasmRuntime runtime,
        PluginRegistry pluginRegistry,
        Microsoft.Extensions.DependencyInjection.IServiceScopeFactory? scopeFactory = null,
        Reeve.Application.Versioning.IHostRuntimeVersion? hostRuntime = null) =>
        new(
            runtime,
            pluginRegistry,
            new WorkflowBlockRegistry(Array.Empty<IWorkflowBlockFactory>(), Array.Empty<IWorkflowBlockRegistration>(), true),
            new TriggerPluginRegistry(Array.Empty<ITriggerPluginFactory>(), Array.Empty<ITriggerPluginRegistration>()),
            scopeFactory ?? Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            NullLoggerFactory.Instance,
            Options.Create(new PluginsOptions()),
            NullLogger<WasmRegistrar>.Instance,
            new Reeve.Tests.Shared.Fakes.FakeTargetableTypes(), TestTypeRegistry.Create(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(), hostRuntime: hostRuntime ?? Reeve.Application.Versioning.HostRuntimeVersion.Current);

    private static PluginRegistry EmptyPluginRegistry() =>
        new(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
            new DiscoveryMatcherIndex(new List<DiscoveryMatcher>()));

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
            InstalledPluginManifest.TryRead(dir)!, Reeve.Application.Versioning.HostRuntimeVersion.Current, runtime, requireSignature: false,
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
            InstalledPluginManifest.TryRead(dir)!, Reeve.Application.Versioning.HostRuntimeVersion.Current, runtime, requireSignature: false,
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
              "minSdkVersion": "1.0.0",
              "moduleAssetName": "old.wasm",
              "abiVersion": "2.0.0",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, "old.wasm"), [0x00, 0x61, 0x73, 0x6D]);

        var gateRuntime = Substitute.For<IWasmRuntime>();
        var gate = await WasmManifestGate.EvaluateAsync(
            InstalledPluginManifest.TryRead(dir)!, Reeve.Application.Versioning.HostRuntimeVersion.Current, gateRuntime, requireSignature: false,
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

    public static TheoryData<string?, string, bool> RefusedFloors()
    {
        var sdk = Reeve.Application.Versioning.HostRuntimeVersion.Current.SdkVersion;
        return new()
        {
            { null, "sdk_floor_missing", false },
            { $"{sdk.Major + 1}.0.0", "sdk_major_mismatch", true },
            { $"{Math.Max(sdk.Major - 1, 0)}.0.0", "sdk_major_mismatch", false },
            { $"{sdk.Major}.{sdk.Minor + 1}.0", "sdk_too_old", true },
        };
    }

    private static string CreateWasmInstallWithFloor(string root, string? floor)
    {
        var dir = Path.Combine(root, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(dir);
        var floorMember = floor is null ? "" : $"\"minSdkVersion\": \"{floor}\",";
        File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "wasm-floor",
              "version": "1.0.0",
              "loader": "wasm",
              {{floorMember}}
              "moduleAssetName": "floor.wasm",
              "abiVersion": "1.0.0",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, "floor.wasm"), [0x00, 0x61, 0x73, 0x6D]);
        return dir;
    }

    [Theory]
    [MemberData(nameof(RefusedFloors))]
    public async Task Gate_and_registrar_both_refuse_a_wasm_manifest_whose_sdk_floor_this_host_cannot_meet(string? floor, string reason, bool upgradeCures)
    {
        var root = Path.Combine(Path.GetTempPath(), "GateParity_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var dir = CreateWasmInstallWithFloor(root, floor);

        var gateRuntime = Substitute.For<IWasmRuntime>();
        var gate = await WasmManifestGate.EvaluateAsync(
            InstalledPluginManifest.TryRead(dir)!, Reeve.Application.Versioning.HostRuntimeVersion.Current, gateRuntime, requireSignature: false,
            NullLogger.Instance, CancellationToken.None);
        gate.Passed.Should().BeFalse();
        gate.DeclineReason.Should().Be(reason);
        gate.UpgradeHostCures.Should().Be(upgradeCures);
        gateRuntime.DidNotReceive().LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>());

        var pluginRegistry = EmptyPluginRegistry();
        var outcome = await BuildRegistrar(Substitute.For<IWasmRuntime>(), pluginRegistry)
            .RegisterOrReplaceAsync(InstalledPluginManifest.TryRead(dir)!, null, CancellationToken.None);
        outcome.Registered.Should().BeFalse();
        outcome.DeclineReason.Should().Be(reason);
        outcome.UpgradeHostCures.Should().Be(upgradeCures);
        outcome.Result.Should().BeOfType<Reeve.Infrastructure.Plugins.Runtime.CallResult.Failed>()
            .Which.UpgradeHostCures.Should().Be(upgradeCures);
        pluginRegistry.Find("wasm-floor").Should().BeNull();
    }

    [Fact]
    public async Task The_gate_admits_a_wasm_manifest_whose_sdk_floor_this_host_meets()
    {
        var root = Path.Combine(Path.GetTempPath(), "GateParity_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var sdk = Reeve.Application.Versioning.HostRuntimeVersion.Current.SdkVersion;
        var dir = CreateWasmInstallWithFloor(root, $"{sdk.Major}.0.0");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink)));

        var gate = await WasmManifestGate.EvaluateAsync(
            InstalledPluginManifest.TryRead(dir)!, Reeve.Application.Versioning.HostRuntimeVersion.Current, runtime, requireSignature: false,
            NullLogger.Instance, CancellationToken.None);

        gate.Passed.Should().BeTrue();
    }

    [Fact]
    public async Task Warn_mode_admits_a_wasm_manifest_whose_floor_is_only_too_new_but_not_one_without_a_floor()
    {
        var root = Path.Combine(Path.GetTempPath(), "GateParity_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var host = Reeve.Application.Versioning.HostRuntimeVersion.Current;
        var warn = new Reeve.Application.Versioning.HostRuntimeVersion(host.Major, host.HostVersion, WarnOnFloor: true) { SdkVersion = host.SdkVersion };
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink)));

        var tooNew = await WasmManifestGate.EvaluateAsync(
            InstalledPluginManifest.TryRead(CreateWasmInstallWithFloor(root, $"{host.SdkVersion.Major}.{host.SdkVersion.Minor + 1}.0"))!,
            warn, runtime, requireSignature: false, NullLogger.Instance, CancellationToken.None);
        var missing = await WasmManifestGate.EvaluateAsync(
            InstalledPluginManifest.TryRead(CreateWasmInstallWithFloor(root, null))!,
            warn, runtime, requireSignature: false, NullLogger.Instance, CancellationToken.None);

        tooNew.Passed.Should().BeTrue();
        tooNew.UnmetFloor.Should().Be(new Reeve.PluginPackaging.SemVer(host.SdkVersion.Major, host.SdkVersion.Minor + 1, 0));
        missing.Passed.Should().BeFalse();
        missing.DeclineReason.Should().Be("sdk_floor_missing");
    }

    [Fact]
    public async Task A_met_floor_leaves_no_unmet_floor_even_in_warn_mode()
    {
        var root = Path.Combine(Path.GetTempPath(), "GateParity_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var host = Reeve.Application.Versioning.HostRuntimeVersion.Current;
        var warn = new Reeve.Application.Versioning.HostRuntimeVersion(host.Major, host.HostVersion, WarnOnFloor: true) { SdkVersion = host.SdkVersion };
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink)));

        var gate = await WasmManifestGate.EvaluateAsync(
            InstalledPluginManifest.TryRead(CreateWasmInstallWithFloor(root, host.SdkVersion.ToString()))!,
            warn, runtime, requireSignature: false, NullLogger.Instance, CancellationToken.None);

        gate.Passed.Should().BeTrue();
        gate.UnmetFloor.Should().BeNull();
    }

    [Fact]
    public async Task Registering_a_wasm_plugin_below_its_floor_in_warn_mode_audits_the_compatibility_warning()
    {
        var root = Path.Combine(Path.GetTempPath(), "GateParity_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var host = Reeve.Application.Versioning.HostRuntimeVersion.Current;
        var warn = new Reeve.Application.Versioning.HostRuntimeVersion(host.Major, host.HostVersion, WarnOnFloor: true) { SdkVersion = host.SdkVersion };
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink)));
        var audited = new TaskCompletionSource<Reeve.Application.Auditing.AuditEntry>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Substitute.For<Reeve.Application.Auditing.IAuditWriter>();
        writer.WriteAsync(Arg.Do<Reeve.Application.Auditing.AuditEntry>(e => audited.TrySetResult(e)), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(Reeve.Application.Auditing.IAuditWriter)).Returns(writer);
        var scope = Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopeFactory = Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);
        var dir = CreateWasmInstallWithFloor(root, $"{host.SdkVersion.Major}.{host.SdkVersion.Minor + 1}.0");

        var outcome = await BuildRegistrar(runtime, EmptyPluginRegistry(), scopeFactory, warn)
            .RegisterOrReplaceAsync(InstalledPluginManifest.TryRead(dir)!, null, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        (await audited.Task.WaitAsync(TimeSpan.FromSeconds(30))).Action.Should().Be("plugin.compatibility.warned");
    }
}
