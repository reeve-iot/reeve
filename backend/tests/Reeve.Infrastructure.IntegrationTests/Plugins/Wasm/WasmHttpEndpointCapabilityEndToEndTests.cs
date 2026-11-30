using System.Collections.Generic;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

public sealed class WasmHttpEndpointCapabilityEndToEndTests
{
    private const string PluginTypeId = "reeve.example.http-endpoint";

    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "http-endpoint-echo.wasm"));

    private static PluginManifestPermissions Perms(params string[] codes) =>
        new(codes, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    private static async Task<WasmPluginDescriptor> DescribeFixtureAsync(ExtismWasmRuntime runtime)
    {
        var probe = runtime.LoadModule(FixturePath, new WasmModuleOptions());
        return await runtime.DescribeAsync(probe, CancellationToken.None);
    }

    [Fact]
    public void Fixture_is_present()
    {
        File.Exists(FixturePath).Should().BeTrue($"the committed http-endpoint fixture must exist at {FixturePath}");
    }

    [Fact]
    public async Task Describe_reports_an_http_endpoint_kind()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        var descriptor = await DescribeFixtureAsync(runtime);

        descriptor.Kind.Should().Be(WasmPluginKind.HttpEndpoint);
        descriptor.DisplayName.Should().Be("Path Echo Endpoint");
        descriptor.RequestedPermissions.Should().Contain("http.endpoints");
    }

    [Fact]
    public async Task Handle_request_echoes_the_path_through_real_libextism()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var descriptor = await DescribeFixtureAsync(runtime);

        var host = Substitute.For<IPluginHostServices>();
        var factory = new WasmPluginFactoryProxy(PluginTypeId, FixturePath, descriptor, Perms("http.endpoints"), runtime);
        await using var plugin = (WasmHttpEndpointProxy)factory.Create(
            Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.StartAsync(CancellationToken.None);

        var request = new HttpEndpointRequest(
            "GET", "ping", "n=1",
            new Dictionary<string, string> { ["x-trace"] = "abc" }, null);

        var response = await plugin.HandleRequestAsync(request, CancellationToken.None);

        response.Status.Should().Be(200);
        response.Body.Should().Contain("\"path\":\"ping\"");
        response.Body.Should().Contain("\"method\":\"GET\"");
        response.Headers.Should().ContainKey("x-echo-path").WhoseValue.Should().Be("ping");
    }
}
