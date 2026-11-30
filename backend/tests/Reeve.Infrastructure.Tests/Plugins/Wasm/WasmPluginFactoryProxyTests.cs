using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmPluginFactoryProxyTests
{
    private const string PluginTypeId = "acme.notify";
    private const string WasmPath = "/installed/acme.notify/1.0.0/notify.wasm";

    private static WasmPluginDescriptor Descriptor(string? displayName = "Acme Notifier") => new(
        SchemaVersion: "1.0.0",
        WorkflowBlocks: Array.Empty<WasmBlockDescriptor>(),
        Kind: WasmPluginKind.NotificationSink,
        DisplayName: displayName,
        Description: "Sends notifications.",
        Category: "notification",
        ConfigSchema: new[]
        {
            new PluginConfigField("webhookUrl", "Webhook URL", PluginConfigFieldType.Text, true, false, null, null),
        },
        RequestedPermissions: new[] { PluginPermissions.HttpOutbound },
        RequestedDeviceTypes: Array.Empty<string>());

    private static WasmPluginFactoryProxy Build(IWasmRuntime runtime, WasmPluginDescriptor? descriptor = null) =>
        new(PluginTypeId, WasmPath, descriptor ?? Descriptor(),
            new PluginManifestPermissions(
                new[] { PluginPermissions.HttpOutbound },
                Array.Empty<string>(),
                Array.Empty<string>(),
                new[] { "*" }),
            runtime);

    [Fact]
    public void Surface_is_sourced_from_descriptor_and_manifest()
    {
        var factory = Build(Substitute.For<IWasmRuntime>());

        factory.PluginTypeId.Should().Be(PluginTypeId);
        factory.DisplayName.Should().Be("Acme Notifier");
        factory.Category.Should().Be(PluginCategory.Output);
        factory.ConfigurationSchema.Should().ContainSingle(f => f.Name == "webhookUrl");
        factory.RequestedPermissions.Should().Contain(PluginPermissions.HttpOutbound);
    }

    [Fact]
    public void DisplayName_falls_back_to_plugin_type_id_when_descriptor_omits_it()
    {
        var factory = Build(Substitute.For<IWasmRuntime>(), Descriptor(displayName: null));

        factory.DisplayName.Should().Be(PluginTypeId);
    }

    [Fact]
    public void RequestedHosts_returns_the_manifest_hosts()
    {
        var proxy = new WasmPluginFactoryProxy(
            PluginTypeId, WasmPath, Descriptor(),
            new PluginManifestPermissions(
                new[] { PluginPermissions.HttpOutbound },
                Array.Empty<string>(),
                Array.Empty<string>(),
                new[] { "*.spotify.com", "accounts.google.com" }),
            Substitute.For<IWasmRuntime>());

        proxy.RequestedHosts.Should().BeEquivalentTo(new[] { "*.spotify.com", "accounts.google.com" },
            "RequestedHosts must mirror the manifest's Hosts so WASM plugins are not silently deny-all");
    }

    [Fact]
    public void RequestedHosts_is_empty_when_manifest_declares_no_hosts()
    {
        var proxy = new WasmPluginFactoryProxy(
            PluginTypeId, WasmPath, Descriptor(),
            new PluginManifestPermissions(
                new[] { PluginPermissions.HttpOutbound },
                Array.Empty<string>(),
                Array.Empty<string>(),
                Array.Empty<string>()),
            Substitute.For<IWasmRuntime>());

        proxy.RequestedHosts.Should().BeEmpty(
            "an empty Hosts in the manifest means DENY-ALL egress — the proxy must not fabricate hosts");
    }

    [Fact]
    public void Create_loads_a_capability_module_linked_to_the_grant_scoped_host_services()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(WasmPath, Arg.Any<WasmModuleOptions>()).Returns(module);
        var factory = Build(runtime);
        var host = Substitute.For<IPluginHostServices>();

        var plugin = factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), host);

        plugin.Should().BeOfType<WasmNotificationSinkProxy>();
        runtime.Received(1).LoadModule(
            WasmPath,
            Arg.Is<WasmModuleOptions>(o => ReferenceEquals(o.HostServices, host)));
    }
}
