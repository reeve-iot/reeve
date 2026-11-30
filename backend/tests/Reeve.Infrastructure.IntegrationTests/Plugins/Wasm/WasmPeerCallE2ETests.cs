using System.Collections.Generic;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

public sealed class WasmPeerCallE2ETests
{
    private const string PluginTypeId = "reeve.example.peer-service";

    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "peer-service.wasm"));

    private static PluginManifestPermissions Perms(params string[] codes) =>
        new(codes, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    [Fact]
    public async Task Handle_peer_call_round_trips_through_real_libextism()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var probe = runtime.LoadModule(FixturePath, new WasmModuleOptions());
        var descriptor = await runtime.DescribeAsync(probe, CancellationToken.None);

        descriptor.Kind.Should().Be(WasmPluginKind.NotificationSink);
        descriptor.ExposesPeerCall.Should().BeTrue("the peer-service fixture opts into the peer-RPC producer side");

        var host = Substitute.For<IPluginHostServices>();
        var factory = new WasmPluginFactoryProxy(PluginTypeId, FixturePath, descriptor, Perms(), runtime);
        await using var plugin = (WasmNotificationSinkProxy)factory.Create(
            Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.StartAsync(CancellationToken.None);

        ((IPeerCallHandler)plugin).ExposesPeerCalls.Should().BeTrue();

        var reply = await ((IPeerCallHandler)plugin).HandlePeerCallAsync(
            new PeerCallContext("consumer.type", Guid.NewGuid()), "{\"q\":1}", CancellationToken.None);

        using var doc = JsonDocument.Parse(reply);
        doc.RootElement.GetProperty("from").GetString().Should().Be("peer-service");
        doc.RootElement.GetProperty("calledBy").GetString().Should().Be("consumer.type");
        doc.RootElement.GetProperty("echo").GetString().Should().Be("{\"q\":1}");
    }
}
