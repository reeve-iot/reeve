using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Providers.Docker;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class DockerGatewayUrlParityTests
{
    private const string NoDaemon = "unix:///nonexistent/reeve-parity-test.sock";

    public static TheoryData<string?, string?, bool> Rows() => new()
    {
        { null, null, false },
        { "ws://gw.example:8080", null, false },
        { "ws://127.0.0.1:8080", null, true },
        { "  ws://localhost  ", null, true },
        { "ws://LOCALHOST:8080", null, true },
        { "ws://127.5.5.5", null, true },
        { "ws://[::1]:8080", null, true },
        { "ws://0.0.0.0:8080", null, true },
        { "ws://[::]:8080", null, true },
        { "ws://localhost.example", null, false },
        { "not a url", null, false },
        { "   ", "ws://127.0.0.1:9000", true },
        { null, "wss://gw.example", false },
        { null, "http://localhost", true },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public void The_gateway_url_check_is_the_reference_check(string? dockerGatewayUrl, string? manualExternalGatewayUrl, bool warns)
    {
        var rowJson = JsonSerializer.Serialize(new
        {
            providers = new
            {
                docker = new { gatewayUrl = dockerGatewayUrl, socketUri = NoDaemon },
                manual = new { externalGatewayUrl = manualExternalGatewayUrl },
            },
        });
        var baseUrl = new GatewayBaseUrlBuilder(Options.Create(new GatewayEndpointOptions()), () => null)
            .BaseUrlFor(DockerProvider.Id, GatewaySettingsRow.From(JsonDocument.Parse(rowJson).RootElement));
        var check = DockerGatewayUrlChecks.For(baseUrl);

        check.Passed.Should().Be(!warns, $"reference result for base {baseUrl}");
        check.Id.Should().StartWith(DockerGatewayUrlChecks.UrlCheckId);
    }
}
