using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmPeerCallProxyTests
{
    private const string PluginTypeId = "acme.spotify";

    [Fact]
    public async Task exposing_proxy_calls_handle_peer_call_with_caller_and_payload_and_returns_reply()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        string? capturedInput = null;
        runtime.CallAsync(module, "handle_peer_call", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => { capturedInput = ci.ArgAt<string>(2); return Task.FromResult("{\"track\":\"X\"}"); });

        var proxy = new WasmNotificationSinkProxy(runtime, module, PluginTypeId, exposesPeerCall: true);
        var callerId = Guid.NewGuid();

        var reply = await ((IPeerCallHandler)proxy).HandlePeerCallAsync(
            new PeerCallContext("consumer.type", callerId), "{\"q\":1}", CancellationToken.None);

        reply.Should().Be("{\"track\":\"X\"}");
        proxy.ExposesPeerCalls.Should().BeTrue();

        capturedInput.Should().NotBeNull();
        using var wire = JsonDocument.Parse(capturedInput!);
        wire.RootElement.GetProperty("callerPluginTypeId").GetString().Should().Be("consumer.type");
        wire.RootElement.GetProperty("callerInstanceId").GetString().Should().Be(callerId.ToString());
        wire.RootElement.GetProperty("payload").GetString().Should().Be("{\"q\":1}");
    }

    [Fact]
    public void non_exposing_proxy_reports_not_peer_callable()
    {
        var proxy = new WasmHttpEndpointProxy(
            Substitute.For<IWasmRuntime>(), Substitute.For<IWasmModule>(), PluginTypeId, exposesPeerCall: false);

        ((IPeerCallHandler)proxy).ExposesPeerCalls.Should().BeFalse();
    }

    [Fact]
    public void factory_threads_exposesPeerCall_from_descriptor_into_the_proxy()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);

        var descriptor = new WasmPluginDescriptor(
            SchemaVersion: "1.0.0",
            WorkflowBlocks: Array.Empty<WasmBlockDescriptor>(),
            Kind: WasmPluginKind.NotificationSink,
            ExposesPeerCall: true);

        var factory = new WasmPluginFactoryProxy(
            PluginTypeId, "/installed/acme.spotify/1.0.0/p.wasm", descriptor,
            new PluginManifestPermissions(
                new[] { PluginPermissions.HttpOutbound }, Array.Empty<string>(), Array.Empty<string>(), new[] { "*" }),
            runtime);

        var host = Substitute.For<IPluginHostServices>();
        var plugin = factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), host);

        plugin.Should().BeAssignableTo<IPeerCallHandler>();
        ((IPeerCallHandler)plugin).ExposesPeerCalls.Should().BeTrue();
    }
}
