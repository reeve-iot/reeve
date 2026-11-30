using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class GatewaySettingsRowTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Reads_the_open_map()
    {
        var row = GatewaySettingsRow.From(Json("""
            {"providers":{"docker":{"gatewayUrl":"ws://d"},"kubernetes":{"gatewayUrl":"ws://k","namespace":"ns"},
             "manual":{"externalGatewayUrl":"wss://m"}}}
            """));

        row.Should().Be(new GatewaySettingsRow("ws://d", "ws://k", "ns", "wss://m"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void A_row_with_nothing_reads_empty(string json)
        => GatewaySettingsRow.From(Json(json)).Should().Be(GatewaySettingsRow.Empty);
}
