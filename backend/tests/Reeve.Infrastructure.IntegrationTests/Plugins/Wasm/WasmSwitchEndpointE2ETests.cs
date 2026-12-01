using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

public sealed class WasmSwitchEndpointE2ETests
{
    public static TheoryData<string> Fixtures => new() { "switch-endpoint.wasm", "go-switch-endpoint.wasm" };

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task Describe_reports_an_http_endpoint_requesting_http_endpoints(string fixture)
    {
        using var runtime = NewRuntime();
        var module = runtime.LoadModule(FixturePath(fixture), new WasmModuleOptions());

        var descriptor = await runtime.DescribeAsync(module, CancellationToken.None);

        descriptor.Kind.Should().Be(WasmPluginKind.HttpEndpoint);
        descriptor.RequestedPermissions.Should().Equal(PluginPermissions.HttpEndpoints);
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task A_posted_state_announces_a_typed_switch_and_emits_its_canonical_state(string fixture)
    {
        var sink = Substitute.For<IDeviceEventSink>();
        TypedDiscoveredDevice? discovered = null;
        sink.When(s => s.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(ci => discovered = (TypedDiscoveredDevice)ci[0]);
        CanonicalDevice? state = null;
        sink.When(s => s.DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<CanonicalDevice>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()))
            .Do(ci => state = (CanonicalDevice)ci[1]);
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(sink);
        using var runtime = NewRuntime();
        var module = runtime.LoadModule(FixturePath(fixture), new WasmModuleOptions { HostServices = host });

        var status = await PostAsync(runtime, module, "switch", "ON");

        status.Should().Be(204);
        discovered.Should().BeOfType<DiscoveredSwitchDevice>().Which.SourceId.Should().Be("endpoint-switch-1");
        var sw = state.Should().BeOfType<SwitchDevice>().Subject;
        sw.SourceId.Should().Be("endpoint-switch-1");
        sw.Channels.Should().ContainSingle().Which.Should().Be(new SwitchChannel(1, IsOn: true));
        await sink.Received(1).DeviceAvailabilityChangedAsync("endpoint-switch-1", true, Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task A_request_to_another_path_emits_nothing(string fixture)
    {
        var sink = Substitute.For<IDeviceEventSink>();
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(sink);
        using var runtime = NewRuntime();
        var module = runtime.LoadModule(FixturePath(fixture), new WasmModuleOptions { HostServices = host });

        var status = await PostAsync(runtime, module, "other", "ON");

        status.Should().Be(404);
        sink.ReceivedCalls().Should().BeEmpty();
    }

    internal static async Task<int> PostAsync(IWasmRuntime runtime, IWasmModule module, string path, string body)
    {
        var request = JsonSerializer.Serialize(new { method = "POST", path, headers = new Dictionary<string, string>(), body });
        var reply = await runtime.CallAsync(module, "handle_request", request, CancellationToken.None);
        using var response = JsonDocument.Parse(reply);
        return response.RootElement.GetProperty("status").GetInt32();
    }

    internal static string FixturePath(string fixture) => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", fixture));

    private static ExtismWasmRuntime NewRuntime() => new(
        NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
}
