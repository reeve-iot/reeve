using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmRegistrarTests
{
    private static string CreateWasmInstall(string pluginTypeId, string module, string permissionsJson = "[]")
    {
        var dir = Path.Combine(Path.GetTempPath(), "WasmRegistrarTests_" + Guid.NewGuid().ToString("N"));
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

    private static string CreateWasmInstallWithHosts(string pluginTypeId, string module, string hostsJson)
    {
        var dir = Path.Combine(Path.GetTempPath(), "WasmRegistrarTests_" + Guid.NewGuid().ToString("N"));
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
              "hosts": {{hostsJson}},
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, module), [0x00, 0x61, 0x73, 0x6D]);
        return dir;
    }

    private static InstalledPluginManifest ReadManifest(string dir) =>
        InstalledPluginManifest.TryRead(dir)!;

    private static WasmRegistrar BuildRegistrar(
        IWasmRuntime runtime,
        PluginRegistry pluginRegistry,
        WorkflowBlockRegistry blockRegistry,
        TriggerPluginRegistry triggerRegistry,
        PluginsOptions? options = null) =>
        new(
            runtime,
            pluginRegistry,
            blockRegistry,
            triggerRegistry,
            Substitute.For<IServiceScopeFactory>(),
            NullLoggerFactory.Instance,
            Microsoft.Extensions.Options.Options.Create(options ?? new PluginsOptions()),
            NullLogger<WasmRegistrar>.Instance,
            new Reeve.Tests.Shared.Fakes.FakeTargetableTypes(), TestTypeRegistry.Create(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(), hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current);

    private static PluginRegistry EmptyPluginRegistry() =>
        new(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
            new DiscoveryMatcherIndex(new List<DiscoveryMatcher>()));

    private static WorkflowBlockRegistry EmptyBlockRegistry() =>
        new(Array.Empty<IWorkflowBlockFactory>(), Array.Empty<IWorkflowBlockRegistration>(), true);

    private static TriggerPluginRegistry EmptyTriggerRegistry() =>
        new(Array.Empty<ITriggerPluginFactory>(), Array.Empty<ITriggerPluginRegistration>());

    [Fact]
    public async Task RegisterOrReplace_notification_sink_adds_a_factory_proxy_to_the_plugin_registry()
    {
        var dir = CreateWasmInstall("wasm-notify", "notify.wasm", "[\"http.outbound\"]");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink,
                RequestedPermissions: ["http.outbound"])));

        var pluginRegistry = EmptyPluginRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, EmptyBlockRegistry(), EmptyTriggerRegistry());

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        outcome.Kind.Should().Be(WasmPluginKind.NotificationSink);
        outcome.PluginTypeId.Should().Be("wasm-notify");
        outcome.DeclineReason.Should().BeNull();

        var factory = pluginRegistry.Find("wasm-notify");
        factory.Should().BeOfType<WasmPluginFactoryProxy>(
            "a NotificationSink kind must register an IPluginFactory the instance manager can start");
        pluginRegistry.IsInstanceless("wasm-notify").Should().BeFalse(
            "a factory kind has a per-instance lifecycle, so it is NOT instanceless");
    }

    [Fact]
    public async Task RegisterOrReplace_echo_mismatch_declines_and_leaves_the_registry_empty()
    {
        var dir = CreateWasmInstall("wasm-overreach", "over.wasm", "[\"http.outbound\"]");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink,
                RequestedPermissions: ["http.outbound", "devices.control"])));

        var pluginRegistry = EmptyPluginRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, EmptyBlockRegistry(), EmptyTriggerRegistry());

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        outcome.Registered.Should().BeFalse(
            "a module may not request more permissions than its signed manifest declares");
        outcome.DeclineReason.Should().NotBeNullOrWhiteSpace();
        pluginRegistry.Find("wasm-overreach").Should().BeNull();
    }

    [Fact]
    public async Task RegisterOrReplace_unsupported_abi_declines_without_loading_the_module()
    {
        var dir = Path.Combine(Path.GetTempPath(), "WasmRegistrarTests_" + Guid.NewGuid().ToString("N"));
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

        var runtime = Substitute.For<IWasmRuntime>();
        var pluginRegistry = EmptyPluginRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, EmptyBlockRegistry(), EmptyTriggerRegistry());

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        outcome.Registered.Should().BeFalse("abiVersion 2.0.0 is outside the host's supported range (major 1)");
        runtime.DidNotReceive().LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>());
    }

    [Fact]
    public async Task RegisterOrReplace_block_adds_block_to_workflow_registry_and_marks_instanceless()
    {
        var dir = CreateWasmInstall("wasm-hello", "hello.wasm");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0",
                [new WasmBlockDescriptor("hello", "Hello", null, null,
                    [new BlockPortDefinition("name", "Name", PortValueType.String, IsRequired: true)],
                    [], IsIdempotent: true)],
                WasmPluginKind.Block)));

        var pluginRegistry = EmptyPluginRegistry();
        var blockRegistry = EmptyBlockRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, blockRegistry, EmptyTriggerRegistry());

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        outcome.Kind.Should().Be(WasmPluginKind.Block);
        blockRegistry.Find("hello").Should().NotBeNull(
            "a Block kind must add its block factory to the live WorkflowBlockRegistry");
        pluginRegistry.IsInstanceless("wasm-hello").Should().BeTrue(
            "a WASM block has no IPluginFactory, so an enabled instance must benign-skip not fault");
    }

    [Fact]
    public async Task RegisterOrReplace_declines_a_block_whose_declaration_the_library_refuses()
    {
        var dir = CreateWasmInstall("wasm-generic", "generic.wasm");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0",
                [new WasmBlockDescriptor("generic", "Generic", null, null,
                    [new BlockPortDefinition("value", "Value", PortValueType.OfDeclaration("$T"), IsRequired: true)],
                    [], IsIdempotent: true)],
                WasmPluginKind.Block)));
        var blockRegistry = EmptyBlockRegistry();
        var registrar = BuildRegistrar(runtime, EmptyPluginRegistry(), blockRegistry, EmptyTriggerRegistry());

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), "2.0.1", CancellationToken.None);

        outcome.Registered.Should().BeFalse("a port naming a type parameter the block does not declare is refused");
        outcome.DeclineReason.Should().StartWith("block_declaration_refused:");
        outcome.Result.Should().BeOfType<CallResult.Failed>()
            .Which.Should().Match<CallResult.Failed>(f => f.Version == "2.0.1" && f.RepeatsOnBoot, "the refusal is the artifact's own defect");
        blockRegistry.Find("generic").Should().BeNull();
    }

    [Fact]
    public async Task RegisterOrReplace_refuses_a_block_that_takes_an_engine_expression_and_registers_its_siblings()
    {
        var dir = CreateWasmInstall("wasm-expression", "expression.wasm");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0",
                [
                    new WasmBlockDescriptor("when", "When", null, null,
                        [new BlockPortDefinition("Condition", "Condition", PortValueType.OfDeclaration("Expression<Boolean>"), IsRequired: true)],
                        [], IsIdempotent: true),
                    new WasmBlockDescriptor("hello", "Hello", null, null, [], [], IsIdempotent: true),
                ],
                WasmPluginKind.Block)));
        var blockRegistry = EmptyBlockRegistry();
        var registrar = BuildRegistrar(runtime, EmptyPluginRegistry(), blockRegistry, EmptyTriggerRegistry());

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), "1.0.0", CancellationToken.None);

        outcome.Registered.Should().BeTrue("one block that is not an action does not decline its plugin");
        blockRegistry.Find("when").Should().BeNull("a plugin block receives its inputs as values and evaluates no engine expression");
        blockRegistry.Find("hello").Should().NotBeNull();
    }

    [Fact]
    public async Task RegisterOrReplace_trigger_registers_factory_and_marks_instanceless()
    {
        var dir = CreateWasmInstall("wasm-trigger", "trigger.wasm");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.Trigger)));

        var pluginRegistry = EmptyPluginRegistry();
        var triggerRegistry = EmptyTriggerRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, EmptyBlockRegistry(), triggerRegistry);

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        outcome.Kind.Should().Be(WasmPluginKind.Trigger);
        triggerRegistry.Find("wasm-trigger").Should().NotBeNull(
            "a Trigger kind must register an ITriggerPluginFactory in the live TriggerPluginRegistry");
        pluginRegistry.IsInstanceless("wasm-trigger").Should().BeTrue();
    }

    [Theory]
    [InlineData(WasmPluginKind.MqttSubscriber)]
    [InlineData(WasmPluginKind.DeviceDriver)]
    public async Task RegisterOrReplace_refuses_a_removed_mqtt_kind(WasmPluginKind kind)
    {
        var dir = CreateWasmInstall("wasm-driver", "driver.wasm");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], kind)));

        var pluginRegistry = EmptyPluginRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, EmptyBlockRegistry(), EmptyTriggerRegistry());

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), "1.0.0", CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        outcome.Result.Should().Be(new CallResult.Failed("removed_kind", "1.0.0") { RepeatsOnBoot = true });
        pluginRegistry.Find("wasm-driver").Should().BeNull();
        runtime.Received(1).Evict(module);
    }

    [Fact]
    public async Task RegisterOrReplace_with_RequireSignatureWasm_false_registers_an_unsigned_module()
    {
        var dir = CreateWasmInstall("wasm-unsigned", "unsigned.wasm");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink)));

        var pluginRegistry = EmptyPluginRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, EmptyBlockRegistry(), EmptyTriggerRegistry());

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        outcome.Registered.Should().BeTrue(
            "RequireSignatureWasm=false must register unsigned wasm modules without restriction");
        pluginRegistry.Find("wasm-unsigned").Should().BeOfType<WasmPluginFactoryProxy>();
    }

    [Fact]
    public async Task RegisterOrReplace_with_RequireSignatureWasm_true_declines_an_unsigned_module_without_loading_it()
    {
        var dir = CreateWasmInstall("wasm-unsigned-strict", "strict.wasm");
        var runtime = Substitute.For<IWasmRuntime>();

        var pluginRegistry = EmptyPluginRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, EmptyBlockRegistry(), EmptyTriggerRegistry(),
            new PluginsOptions { RequireSignatureWasm = true });

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        outcome.Registered.Should().BeFalse("RequireSignatureWasm=true must refuse an unsigned module (fail-closed)");
        outcome.DeclineReason.Should().StartWith("signature_");
        pluginRegistry.Find("wasm-unsigned-strict").Should().BeNull();
        runtime.DidNotReceive().LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>());
    }

    [Fact]
    public async Task RegisterOrReplace_declines_a_module_whose_describe_throws_without_throwing()
    {
        var dir = CreateWasmInstall("wasm-broken", "broken.wasm");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>())
            .Returns<Task<WasmPluginDescriptor>>(_ => throw new WasmInvocationException("describe trap"));

        var pluginRegistry = EmptyPluginRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, EmptyBlockRegistry(), EmptyTriggerRegistry());

        var act = async () => await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);
        var outcome = await act.Should().NotThrowAsync("one broken wasm module must never throw out of the registrar");

        outcome.Subject.Registered.Should().BeFalse();
        outcome.Subject.DeclineReason.Should().Be("describe_failed");
        pluginRegistry.Find("wasm-broken").Should().BeNull();
    }

    [Fact]
    public async Task RegisterOrReplace_notification_factory_exposes_the_manifest_hosts()
    {
        var dir = CreateWasmInstallWithHosts("wasm-notify-hosts", "notify-hosts.wasm",
            """["*.spotify.com","accounts.google.com"]""");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink)));

        var pluginRegistry = EmptyPluginRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, EmptyBlockRegistry(), EmptyTriggerRegistry());

        await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        pluginRegistry.Find("wasm-notify-hosts")!.RequestedHosts
            .Should().BeEquivalentTo(new[] { "*.spotify.com", "accounts.google.com" },
                "RequestedHosts from the manifest must flow through WasmPluginFactoryProxy");
    }

    [Fact]
    public async Task RegisterOrReplace_declines_when_describe_echoes_different_hosts_than_the_manifest()
    {
        var dir = CreateWasmInstallWithHosts("wasm-host-overreach", "host-over.wasm", """["*.spotify.com"]""");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink,
                RequestedHosts: ["*.spotify.com", "evil.example.com"])));

        var pluginRegistry = EmptyPluginRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, EmptyBlockRegistry(), EmptyTriggerRegistry());

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        outcome.Registered.Should().BeFalse(
            "a module whose describe() echoes different hosts than the manifest must be rejected");
        outcome.DeclineReason.Should().Be("echo_mismatch");
        pluginRegistry.Find("wasm-host-overreach").Should().BeNull();
    }

    [Fact]
    public async Task RegisterOrReplace_accepts_a_host_echo_that_differs_only_in_case_or_whitespace()
    {
        var dir = CreateWasmInstallWithHosts("wasm-host-case", "host-case.wasm",
            """["api.spotify.com","accounts.spotify.com"]""");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink,
                RequestedHosts: ["  API.Spotify.COM  ", "Accounts.Spotify.Com"])));

        var pluginRegistry = EmptyPluginRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, EmptyBlockRegistry(), EmptyTriggerRegistry());

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        outcome.Registered.Should().BeTrue(
            "a describe() host echo differing only in case/whitespace must pass (WASM-ECHO-CASE)");
        pluginRegistry.Find("wasm-host-case").Should().BeOfType<WasmPluginFactoryProxy>();
    }

    [Fact]
    public async Task RegisterOrReplace_replaces_an_existing_wasm_factory_of_the_same_id()
    {
        var dir1 = CreateWasmInstall("wasm-notify", "v1.wasm", "[]");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink, DisplayName: "V1")));

        var pluginRegistry = EmptyPluginRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, EmptyBlockRegistry(), EmptyTriggerRegistry());
        await registrar.RegisterOrReplaceAsync(ReadManifest(dir1), null, CancellationToken.None);
        var first = pluginRegistry.Find("wasm-notify");

        var dir2 = CreateWasmInstall("wasm-notify", "v2.wasm", "[]");
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink, DisplayName: "V2")));

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir2), null, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        var second = pluginRegistry.Find("wasm-notify");
        second.Should().NotBeSameAs(first, "an update must REPLACE the prior WASM factory, not skip it");
        second!.DisplayName.Should().Be("V2");
        pluginRegistry.GetAll().Count(f => f.PluginTypeId == "wasm-notify").Should().Be(1,
            "replace must not leave a duplicate registration");
    }

    [Fact]
    public async Task RegisterOrReplace_refuses_to_clobber_a_native_factory_that_holds_the_same_id()
    {
        var nativeFactory = new FakeNativeFactory("shared-id");
        var pluginRegistry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { ["shared-id"] = nativeFactory },
            new DiscoveryMatcherIndex(new List<DiscoveryMatcher>()));

        var dir = CreateWasmInstall("shared-id", "notify.wasm", "[\"http.outbound\"]");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink,
                RequestedPermissions: ["http.outbound"])));

        var registrar = BuildRegistrar(runtime, pluginRegistry, EmptyBlockRegistry(), EmptyTriggerRegistry());

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        outcome.Registered.Should().BeFalse(
            "a non-WASM factory holding the id must not be replaced by a hot-registered WASM proxy");
        outcome.DeclineReason.Should().Be("id_held_by_non_wasm_factory");

        pluginRegistry.Find("shared-id").Should().BeSameAs(nativeFactory,
            "the incumbent native factory must remain in place — the registrar must NOT have unregistered it");
        pluginRegistry.Find("shared-id").Should().NotBeOfType<WasmPluginFactoryProxy>();
    }

    [Fact]
    public async Task RegisterOrReplace_refuses_to_clobber_a_built_in_trigger_that_holds_the_same_id()
    {
        var builtInTrigger = new FakeNativeTriggerFactory("shared-trigger");
        var triggerRegistry = new TriggerPluginRegistry(
            new ITriggerPluginFactory[] { builtInTrigger },
            Array.Empty<ITriggerPluginRegistration>());

        var dir = CreateWasmInstall("shared-trigger", "trigger.wasm");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.Trigger)));

        var pluginRegistry = EmptyPluginRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, EmptyBlockRegistry(), triggerRegistry);

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        outcome.Registered.Should().BeFalse(
            "a built-in (non-WASM) trigger holding the id must not be replaced by a hot-registered WASM trigger");
        outcome.DeclineReason.Should().Be("id_held_by_non_wasm_factory");

        triggerRegistry.Find("shared-trigger").Should().BeSameAs(builtInTrigger,
            "the incumbent built-in trigger must remain in place — the registrar must NOT have unregistered it");
        triggerRegistry.Find("shared-trigger").Should().NotBeOfType<WasmTriggerPluginFactory>();
    }

    [Fact]
    public async Task RegisterOrReplace_replaces_an_existing_wasm_trigger_of_the_same_id()
    {
        var dir1 = CreateWasmInstall("wasm-trigger", "v1.wasm");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.Trigger, DisplayName: "V1")));

        var triggerRegistry = EmptyTriggerRegistry();
        var registrar = BuildRegistrar(runtime, EmptyPluginRegistry(), EmptyBlockRegistry(), triggerRegistry);
        await registrar.RegisterOrReplaceAsync(ReadManifest(dir1), null, CancellationToken.None);
        var first = triggerRegistry.Find("wasm-trigger");
        first.Should().BeOfType<WasmTriggerPluginFactory>();

        var dir2 = CreateWasmInstall("wasm-trigger", "v2.wasm");
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.Trigger, DisplayName: "V2")));

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir2), null, CancellationToken.None);

        outcome.Registered.Should().BeTrue("an update over a same-id WASM trigger must REPLACE, not decline");
        var second = triggerRegistry.Find("wasm-trigger");
        second.Should().NotBeSameAs(first, "an update must REPLACE the prior WASM trigger factory");
        second!.DisplayName.Should().Be("V2");
        triggerRegistry.GetAll().Count(f => f.TriggerTypeId == "wasm-trigger").Should().Be(1,
            "replace must not leave a duplicate registration");
    }

    [Fact]
    public async Task RegisterOrReplace_refuses_to_clobber_a_built_in_block_that_holds_the_same_id()
    {
        var builtInBlock = new FakeNativeBlockFactory("shared-block");
        var blockRegistry = new WorkflowBlockRegistry(
            new IWorkflowBlockFactory[] { builtInBlock },
            Array.Empty<IWorkflowBlockRegistration>(), true);

        var dir = CreateWasmInstall("wasm-block", "block.wasm");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0",
                [new WasmBlockDescriptor("shared-block", "Shadow", null, null, [], [], IsIdempotent: true)],
                WasmPluginKind.Block)));

        var pluginRegistry = EmptyPluginRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, blockRegistry, EmptyTriggerRegistry());

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        outcome.Registered.Should().BeFalse(
            "a built-in (non-WASM) block holding the id must not be replaced by a hot-registered WASM block");
        outcome.DeclineReason.Should().Be("id_held_by_non_wasm_factory");

        blockRegistry.Find("shared-block").Should().BeSameAs(builtInBlock,
            "the incumbent built-in block must remain in place — the registrar must NOT have unregistered it");
        blockRegistry.Find("shared-block").Should().NotBeOfType<WasmWorkflowBlockFactory>();
    }

    private static (IWasmRuntime Runtime, WasmRegistrar Registrar, IWasmModule[] Modules) BlockRuntime(
        WasmPluginKind kind = WasmPluginKind.Block, int modules = 2)
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var loaded = Enumerable.Range(0, modules).Select(_ => Substitute.For<IWasmModule>()).ToArray();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>())
            .Returns(loaded[0], loaded.Skip(1).ToArray());
        runtime.DescribeAsync(Arg.Any<IWasmModule>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0",
                kind == WasmPluginKind.Block
                    ? [new WasmBlockDescriptor("hello", "Hello", null, null, [], [], IsIdempotent: true)]
                    : [],
                kind)));
        var registrar = BuildRegistrar(
            runtime, EmptyPluginRegistry(), EmptyBlockRegistry(), EmptyTriggerRegistry());
        return (runtime, registrar, loaded);
    }

    [Fact]
    public async Task Replacing_a_block_plugin_evicts_the_module_it_replaced_and_keeps_the_new_one()
    {
        var (runtime, registrar, modules) = BlockRuntime();
        var dir = CreateWasmInstall("wasm-hello", "hello.wasm");

        await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);
        await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        runtime.Received(1).Evict(modules[0]);
        runtime.DidNotReceive().Evict(modules[1]);
    }

    [Fact]
    public async Task Re_registering_a_block_plugin_whose_file_is_unchanged_holds_exactly_one_reference()
    {
        var (runtime, registrar, _) = BlockRuntime(modules: 1);
        var dir = CreateWasmInstall("wasm-hello", "hello.wasm");

        await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);
        await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        runtime.Received(2).LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>());
        runtime.Received(1).Evict(Arg.Any<IWasmModule>());
    }

    [Fact]
    public async Task Forgetting_a_block_plugin_evicts_its_module()
    {
        var (runtime, registrar, modules) = BlockRuntime();
        await registrar.RegisterOrReplaceAsync(
            ReadManifest(CreateWasmInstall("wasm-hello", "hello.wasm")), null, CancellationToken.None);

        registrar.ForgetRegisteredBlockIds("wasm-hello");

        runtime.Received(1).Evict(modules[0]);
    }

    [Fact]
    public async Task A_declined_update_leaves_the_incumbent_block_module_cached_and_evicts_the_declined_one()
    {
        var (runtime, registrar, modules) = BlockRuntime();
        var dir = CreateWasmInstall("wasm-hello", "hello.wasm");
        await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);
        runtime.DescribeAsync(modules[1], Arg.Any<CancellationToken>())
            .Returns(Task.FromException<WasmPluginDescriptor>(new WasmInvocationException("bad update")));

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir), null, CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        runtime.Received(1).Evict(modules[1]);
        runtime.DidNotReceive().Evict(modules[0]);
    }

    [Fact]
    public async Task A_factory_kind_does_not_keep_the_module_its_gate_loaded()
    {
        var (runtime, registrar, modules) = BlockRuntime(WasmPluginKind.NotificationSink, modules: 1);

        await registrar.RegisterOrReplaceAsync(
            ReadManifest(CreateWasmInstall("wasm-notify", "notify.wasm")), null, CancellationToken.None);

        runtime.Received(1).Evict(modules[0]);
    }

    [Fact]
    public async Task RegisterOrReplace_replaces_an_existing_wasm_block_of_the_same_id()
    {
        var dir1 = CreateWasmInstall("wasm-block", "v1.wasm");
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0",
                [new WasmBlockDescriptor("hello", "Hello V1", null, null, [], [], IsIdempotent: true)],
                WasmPluginKind.Block)));

        var blockRegistry = EmptyBlockRegistry();
        var registrar = BuildRegistrar(runtime, EmptyPluginRegistry(), blockRegistry, EmptyTriggerRegistry());
        await registrar.RegisterOrReplaceAsync(ReadManifest(dir1), null, CancellationToken.None);
        var first = blockRegistry.Find("hello");
        first.Should().BeOfType<WasmWorkflowBlockFactory>();

        var dir2 = CreateWasmInstall("wasm-block", "v2.wasm");
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0",
                [new WasmBlockDescriptor("hello", "Hello V2", null, null, [], [], IsIdempotent: true)],
                WasmPluginKind.Block)));

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir2), null, CancellationToken.None);

        outcome.Registered.Should().BeTrue("an update over a same-id WASM block must REPLACE, not decline");
        var second = blockRegistry.Find("hello");
        second.Should().NotBeSameAs(first, "an update must REPLACE the prior WASM block factory");
        second!.DisplayName.Should().Be("Hello V2");
        blockRegistry.GetAll().Count(f => f.BlockTypeId == "hello").Should().Be(1,
            "replace must not leave a duplicate registration");
    }

    [Fact]
    public async Task RegisterOrReplace_block_update_with_a_changed_block_id_set_unregisters_the_dropped_id()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);

        var dir1 = CreateWasmInstall("wasm-multiblock", "v1.wasm");
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0",
                [
                    new WasmBlockDescriptor("hello", "Hello V1", null, null, [], [], IsIdempotent: true),
                    new WasmBlockDescriptor("extra", "Extra V1", null, null, [], [], IsIdempotent: true),
                ],
                WasmPluginKind.Block)));

        var blockRegistry = EmptyBlockRegistry();
        var registrar = BuildRegistrar(runtime, EmptyPluginRegistry(), blockRegistry, EmptyTriggerRegistry());
        await registrar.RegisterOrReplaceAsync(ReadManifest(dir1), null, CancellationToken.None);
        blockRegistry.Find("extra").Should().NotBeNull("v1 must register both of its blocks");

        var dir2 = CreateWasmInstall("wasm-multiblock", "v2.wasm");
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0",
                [
                    new WasmBlockDescriptor("hello", "Hello V2", null, null, [], [], IsIdempotent: true),
                    new WasmBlockDescriptor("other", "Other V2", null, null, [], [], IsIdempotent: true),
                ],
                WasmPluginKind.Block)));

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir2), null, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        blockRegistry.Find("extra").Should().BeNull(
            "a dropped block id must be UNREGISTERED on update — else the engine keeps executing v1's stale block");
        blockRegistry.Find("other").Should().NotBeNull("the newly-exported block must be registered");
        var hello = blockRegistry.Find("hello");
        hello.Should().BeOfType<WasmWorkflowBlockFactory>();
        hello!.DisplayName.Should().Be("Hello V2", "a retained block id must point at the v2 factory");
    }

    [Fact]
    public async Task RegisterOrReplace_kind_change_from_trigger_to_block_removes_the_stale_trigger_registration()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);

        var dir1 = CreateWasmInstall("wasm-morph", "v1.wasm");
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.Trigger, DisplayName: "V1 Trigger")));

        var pluginRegistry = EmptyPluginRegistry();
        var blockRegistry = EmptyBlockRegistry();
        var triggerRegistry = EmptyTriggerRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, blockRegistry, triggerRegistry);
        await registrar.RegisterOrReplaceAsync(ReadManifest(dir1), null, CancellationToken.None);
        triggerRegistry.Find("wasm-morph").Should().NotBeNull("v1 must register in the Trigger lane");

        var dir2 = CreateWasmInstall("wasm-morph", "v2.wasm");
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0",
                [new WasmBlockDescriptor("morph-block", "Morph V2", null, null, [], [], IsIdempotent: true)],
                WasmPluginKind.Block)));

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir2), null, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        outcome.Kind.Should().Be(WasmPluginKind.Block);
        triggerRegistry.Find("wasm-morph").Should().BeNull(
            "a kind-changing update must UNREGISTER the stale prior-kind (Trigger) registration for this id");
        blockRegistry.Find("morph-block").Should().BeOfType<WasmWorkflowBlockFactory>(
            "the new Block-kind registration must be live after the kind change");
    }

    [Fact]
    public async Task RegisterOrReplace_kind_change_from_factory_to_trigger_removes_the_stale_factory_registration()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);

        var dir1 = CreateWasmInstall("wasm-morph2", "v1.wasm", "[\"http.outbound\"]");
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink,
                RequestedPermissions: ["http.outbound"])));

        var pluginRegistry = EmptyPluginRegistry();
        var triggerRegistry = EmptyTriggerRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, EmptyBlockRegistry(), triggerRegistry);
        await registrar.RegisterOrReplaceAsync(ReadManifest(dir1), null, CancellationToken.None);
        pluginRegistry.Find("wasm-morph2").Should().BeOfType<WasmPluginFactoryProxy>(
            "v1 must register a startable factory proxy in the PluginRegistry");
        pluginRegistry.IsInstanceless("wasm-morph2").Should().BeFalse("a Factory kind is not instanceless");

        var dir2 = CreateWasmInstall("wasm-morph2", "v2.wasm");
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.Trigger, DisplayName: "V2 Trigger")));

        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dir2), null, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        outcome.Kind.Should().Be(WasmPluginKind.Trigger);
        pluginRegistry.Find("wasm-morph2").Should().BeNull(
            "a kind-changing update must UNREGISTER the stale prior-kind (Factory) registration for this id");
        triggerRegistry.Find("wasm-morph2").Should().BeOfType<WasmTriggerPluginFactory>(
            "the new Trigger-kind registration must be live after the kind change");
        pluginRegistry.IsInstanceless("wasm-morph2").Should().BeTrue(
            "a Trigger has no per-instance lifecycle, so the id must now be instanceless");
    }

    [Fact]
    public async Task RegisterOrReplace_kind_change_does_not_disturb_other_plugin_ids()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);

        var pluginRegistry = EmptyPluginRegistry();
        var blockRegistry = EmptyBlockRegistry();
        var triggerRegistry = EmptyTriggerRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, blockRegistry, triggerRegistry);

        var bystanderDir = CreateWasmInstall("wasm-bystander", "by.wasm");
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.Trigger, DisplayName: "Bystander")));
        await registrar.RegisterOrReplaceAsync(ReadManifest(bystanderDir), null, CancellationToken.None);
        var bystander = triggerRegistry.Find("wasm-bystander");
        bystander.Should().NotBeNull();

        var dir1 = CreateWasmInstall("wasm-subject", "v1.wasm");
        await registrar.RegisterOrReplaceAsync(ReadManifest(dir1), null, CancellationToken.None);
        triggerRegistry.Find("wasm-subject").Should().NotBeNull();

        var dir2 = CreateWasmInstall("wasm-subject", "v2.wasm");
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0",
                [new WasmBlockDescriptor("subject-block", "Subject V2", null, null, [], [], IsIdempotent: true)],
                WasmPluginKind.Block)));
        await registrar.RegisterOrReplaceAsync(ReadManifest(dir2), null, CancellationToken.None);

        triggerRegistry.Find("wasm-subject").Should().BeNull("the subject's stale trigger must be swept");
        triggerRegistry.Find("wasm-bystander").Should().BeSameAs(bystander,
            "a kind-changing update of one id must NOT disturb a different plugin id in the same lane");
    }

    [Fact]
    public async Task RegisterOrReplace_block_lane_sweep_does_not_remove_a_block_owned_by_a_different_plugin()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);

        var pluginRegistry = EmptyPluginRegistry();
        var blockRegistry = EmptyBlockRegistry();
        var triggerRegistry = EmptyTriggerRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, blockRegistry, triggerRegistry);

        var dirB = CreateWasmInstall("wasm-plugin-b", "b.wasm");
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0",
                [new WasmBlockDescriptor("wasm-plugin-a", "Owned By B", null, null, [], [], IsIdempotent: true)],
                WasmPluginKind.Block)));
        await registrar.RegisterOrReplaceAsync(ReadManifest(dirB), null, CancellationToken.None);

        var bBlock = blockRegistry.Find("wasm-plugin-a");
        bBlock.Should().BeOfType<WasmWorkflowBlockFactory>("plugin B must own the 'wasm-plugin-a' block");

        var dirA = CreateWasmInstall("wasm-plugin-a", "a.wasm");
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.Trigger, DisplayName: "A Trigger")));
        var outcome = await registrar.RegisterOrReplaceAsync(ReadManifest(dirA), null, CancellationToken.None);

        outcome.Registered.Should().BeTrue();
        outcome.Kind.Should().Be(WasmPluginKind.Trigger);
        triggerRegistry.Find("wasm-plugin-a").Should().BeOfType<WasmTriggerPluginFactory>(
            "plugin A must register in the Trigger lane");
        blockRegistry.Find("wasm-plugin-a").Should().BeSameAs(bBlock,
            "the block-lane sweep is OWNER-scoped: it must not remove a block owned by a DIFFERENT plugin whose " +
            "BlockTypeId collides with the (re)registering plugin's pluginTypeId");
    }

    private static void DescribesBlocks(IWasmRuntime runtime, IWasmModule module, params string[] blockIds) =>
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0",
                blockIds.Select(id => new WasmBlockDescriptor(id, id, null, null, [], [], IsIdempotent: true)).ToArray(),
                WasmPluginKind.Block)));

    private static (IWasmRuntime Runtime, IWasmModule Module) OneModuleRuntime()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        return (runtime, module);
    }

    [Fact]
    public async Task A_block_plugin_exporting_an_id_another_wasm_plugin_holds_is_declined_and_registers_nothing()
    {
        var (runtime, module) = OneModuleRuntime();
        var blockRegistry = EmptyBlockRegistry();
        var registrar = BuildRegistrar(runtime, EmptyPluginRegistry(), blockRegistry, EmptyTriggerRegistry());
        DescribesBlocks(runtime, module, "acme.shared");
        await registrar.RegisterOrReplaceAsync(ReadManifest(CreateWasmInstall("wasm-holder", "holder.wasm")), null, CancellationToken.None);
        var held = blockRegistry.Find("acme.shared");

        DescribesBlocks(runtime, module, "acme.shared", "acme.newcomer-own");
        var outcome = await registrar.RegisterOrReplaceAsync(
            ReadManifest(CreateWasmInstall("wasm-newcomer", "newcomer.wasm")), "1.0.0", CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        outcome.Result.Should().Be(new CallResult.Failed("block_id_held_by_another_plugin", null));
        blockRegistry.Find("acme.shared").Should().BeSameAs(held, "the id stays with the plugin that holds it");
        blockRegistry.Find("acme.newcomer-own").Should().BeNull("a declined plugin registers none of its blocks");
    }

    [Fact]
    public async Task A_block_plugin_exporting_the_script_block_id_registers_its_other_blocks_but_not_that_one()
    {
        var (runtime, module) = OneModuleRuntime();
        var blockRegistry = EmptyBlockRegistry();
        var registrar = BuildRegistrar(runtime, EmptyPluginRegistry(), blockRegistry, EmptyTriggerRegistry());
        DescribesBlocks(runtime, module, "CSharpScript", "hello");

        await registrar.RegisterOrReplaceAsync(ReadManifest(CreateWasmInstall("wasm-block", "block.wasm")), null, CancellationToken.None);

        blockRegistry.Find("CSharpScript").Should().BeNull(
            "the id is reserved for the plugin type csharp-script even when the deployment switches scripting off");
        blockRegistry.Find("hello").Should().NotBeNull();
    }

    [Fact]
    public async Task An_update_of_a_block_plugin_moves_the_block_generation_once()
    {
        var (runtime, module) = OneModuleRuntime();
        var blockRegistry = EmptyBlockRegistry();
        var registrar = BuildRegistrar(runtime, EmptyPluginRegistry(), blockRegistry, EmptyTriggerRegistry());
        DescribesBlocks(runtime, module, "hello", "extra");
        await registrar.RegisterOrReplaceAsync(ReadManifest(CreateWasmInstall("wasm-block", "v1.wasm")), null, CancellationToken.None);
        var before = long.Parse(((IWorkflowBlocks)blockRegistry).Generation, System.Globalization.CultureInfo.InvariantCulture);

        DescribesBlocks(runtime, module, "hello", "other");
        await registrar.RegisterOrReplaceAsync(ReadManifest(CreateWasmInstall("wasm-block", "v2.wasm")), null, CancellationToken.None);

        long.Parse(((IWorkflowBlocks)blockRegistry).Generation, System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(before + 1, "the kept, added and dropped ids land as one set, so no compile sees a partial one");
        blockRegistry.Find("hello").Should().NotBeNull();
        blockRegistry.Find("other").Should().NotBeNull();
        blockRegistry.Find("extra").Should().BeNull();
    }

    [Fact]
    public async Task A_block_plugin_that_becomes_a_trigger_removes_its_own_blocks()
    {
        var (runtime, module) = OneModuleRuntime();
        var blockRegistry = EmptyBlockRegistry();
        var triggerRegistry = EmptyTriggerRegistry();
        var registrar = BuildRegistrar(runtime, EmptyPluginRegistry(), blockRegistry, triggerRegistry);
        DescribesBlocks(runtime, module, "wasm-changing", "wasm-changing.extra");
        await registrar.RegisterOrReplaceAsync(ReadManifest(CreateWasmInstall("wasm-changing", "v1.wasm")), null, CancellationToken.None);

        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.Trigger, DisplayName: "Now a trigger")));
        var outcome = await registrar.RegisterOrReplaceAsync(
            ReadManifest(CreateWasmInstall("wasm-changing", "v2.wasm")), null, CancellationToken.None);

        outcome.Kind.Should().Be(WasmPluginKind.Trigger);
        triggerRegistry.Find("wasm-changing").Should().NotBeNull();
        blockRegistry.Find("wasm-changing").Should().BeNull();
        blockRegistry.Find("wasm-changing.extra").Should().BeNull();
    }

    [Fact]
    public void WasmRegistrar_resolves_as_a_singleton_with_all_its_dependencies()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<IWasmRuntime>());
        services.AddSingleton(Substitute.For<IServiceScopeFactory>());
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new PluginsOptions()));
        services.AddSingleton(EmptyPluginRegistry());
        services.AddSingleton(EmptyBlockRegistry());
        services.AddSingleton(EmptyTriggerRegistry());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Runtime.ITargetableTypes>(
            new Reeve.Tests.Shared.Fakes.FakeTargetableTypes());
        services.AddSingleton(TestTypeRegistry.Create());
        services.AddSingleton(Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
        services.AddSingleton<Reeve.Application.Versioning.IHostRuntimeVersion>(Reeve.Application.Versioning.HostRuntimeVersion.Current);
        services.AddSingleton<WasmRegistrar>();

        using var provider = services.BuildServiceProvider();

        var first = provider.GetRequiredService<WasmRegistrar>();
        var second = provider.GetRequiredService<WasmRegistrar>();
        first.Should().BeSameAs(second, "WasmRegistrar must be a singleton sharing the live registries");
    }

    [Fact]
    public async Task Boot_loop_over_a_scanned_root_dispatches_each_kind_into_its_own_lane()
    {
        var root = Path.Combine(Path.GetTempPath(), "WasmRegistrarBoot_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var blockDir = Path.Combine(root, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(blockDir);
        File.WriteAllText(Path.Combine(blockDir, "reeve-plugin.json"), """
            { "pluginTypeId":"boot-block","version":"1.0.0","loader":"wasm","minSdkVersion":"1.0.0",
              "moduleAssetName":"b.wasm","abiVersion":"1.0.0",
              "sha256":"0000000000000000000000000000000000000000000000000000000000000000" }
            """);
        File.WriteAllBytes(Path.Combine(blockDir, "b.wasm"), [0x00, 0x61, 0x73, 0x6D]);
        var sinkDir = Path.Combine(root, Guid.NewGuid().ToString("D"), "1.0.0");
        Directory.CreateDirectory(sinkDir);
        File.WriteAllText(Path.Combine(sinkDir, "reeve-plugin.json"), """
            { "pluginTypeId":"boot-sink","version":"1.0.0","loader":"wasm","minSdkVersion":"1.0.0",
              "moduleAssetName":"s.wasm","abiVersion":"1.0.0",
              "sha256":"0000000000000000000000000000000000000000000000000000000000000000" }
            """);
        File.WriteAllBytes(Path.Combine(sinkDir, "s.wasm"), [0x00, 0x61, 0x73, 0x6D]);

        var runtime = Substitute.For<IWasmRuntime>();
        var blockModule = Substitute.For<IWasmModule>();
        var sinkModule = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>())
            .Returns(ci => ((string)ci[0]).EndsWith("b.wasm", StringComparison.Ordinal) ? blockModule : sinkModule);
        runtime.DescribeAsync(blockModule, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0",
                [new WasmBlockDescriptor("boot-hello", "Hello", null, null, [], [], true)],
                WasmPluginKind.Block)));
        runtime.DescribeAsync(sinkModule, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink)));

        var pluginRegistry = EmptyPluginRegistry();
        var blockRegistry = EmptyBlockRegistry();
        var registrar = BuildRegistrar(runtime, pluginRegistry, blockRegistry, EmptyTriggerRegistry());

        foreach (var manifest in InstalledPluginManifest.ScanInstallRoot(root))
            await registrar.RegisterOrReplaceAsync(manifest, null, CancellationToken.None);

        blockRegistry.Find("boot-hello").Should().NotBeNull(
            "the boot loop must dispatch a Block-kind wasm install into the live WorkflowBlockRegistry");
        pluginRegistry.IsInstanceless("boot-block").Should().BeTrue();

        pluginRegistry.Find("boot-sink").Should().BeOfType<WasmPluginFactoryProxy>(
            "the boot loop must dispatch a NotificationSink-kind wasm install into the live PluginRegistry as a startable factory");
        pluginRegistry.IsInstanceless("boot-sink").Should().BeFalse(
            "a notification-sink has a per-instance lifecycle, so it must NOT be marked instanceless");
        pluginRegistry.GetAll().Count(f => f.PluginTypeId == "boot-sink").Should().Be(1,
            "the loop must not double-register");
    }

    private sealed class FakeNativeFactory(string pluginTypeId) : IPluginFactory
    {
        public string PluginTypeId { get; } = pluginTypeId;
        public string DisplayName => "Native";
        public string Description => "A native (in-process) plugin factory.";
        public PluginCategory Category => PluginCategory.Output;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => Array.Empty<PluginConfigField>();
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException("test stub");
    }

    private sealed class FakeNativeTriggerFactory(string triggerTypeId) : ITriggerPluginFactory
    {
        public string TriggerTypeId { get; } = triggerTypeId;
        public string DisplayName => "Built-in Trigger";
        public string Description => "A built-in (in-process) trigger factory.";
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => Array.Empty<PluginConfigField>();
        public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) =>
            throw new NotSupportedException("test stub");
    }

    private sealed class FakeNativeBlockFactory(string blockTypeId) : IWorkflowBlockFactory
    {
        public string BlockTypeId { get; } = blockTypeId;
        public string DisplayName => "Built-in Block";
        public string Description => "A built-in (in-process) block factory.";
        public string Category => "builtin";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => Array.Empty<BlockPortDefinition>();
        public IReadOnlyCollection<BlockPortDefinition> Outputs => Array.Empty<BlockPortDefinition>();
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException("test stub");
    }
}
