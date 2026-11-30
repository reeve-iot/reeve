using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmTriggerPluginFactoryTests
{
    private static WasmPluginDescriptor TriggerDescriptor() =>
        WasmDescriptorJson.Parse("{\"schemaVersion\":\"1.0.0\",\"kind\":\"trigger\",\"displayName\":\"My Trigger\"}");

    private static IServiceScopeFactory ScopeFactory() =>
        new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    private static WasmTriggerPluginFactory NewFactory(IWasmRuntime runtime, PluginManifestPermissions? requested = null) =>
        new("acme.trig", "/x/plugin.wasm", TriggerDescriptor(),
            runtime, NullLoggerFactory.Instance,
            requested ?? PluginManifestPermissions.Empty, ScopeFactory());

    [Fact]
    public void Create_returns_a_trigger_proxy_without_loading_the_module_eagerly()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var factory = NewFactory(runtime);

        var plugin = factory.Create(new Dictionary<string, string>());

        plugin.Should().BeOfType<WasmTriggerProxy>();
        runtime.DidNotReceive().LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>());
    }
}
